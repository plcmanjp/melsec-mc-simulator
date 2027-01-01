using System.Text.Json.Nodes;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Buffers.Binary;
using McSimulator;
using McSimulator.Desktop;
using McSimulator.Scenarios;

static int Port()
{
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    return ((IPEndPoint)listener.LocalEndpoint).Port;
}

static void Check(bool ok, string name)
{
    if (!ok) throw new Exception(name);
    Console.WriteLine($"PASS {name}");
}

static byte[] Bytes(string hex) => Convert.FromHexString(hex);
static async Task<byte[]> Exchange(TcpClient client, string hex)
{
    using var timeout = new CancellationTokenSource(3000);
    var stream = client.GetStream();
    var request = Bytes(hex);
    await stream.WriteAsync(request.AsMemory(0,4),timeout.Token);
    await stream.WriteAsync(request.AsMemory(4),timeout.Token);
    byte[] header = new byte[9];
    await stream.ReadExactlyAsync(header, timeout.Token);
    byte[] body = new byte[BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(7))];
    await stream.ReadExactlyAsync(body, timeout.Token);
    return body;
}

int port = Port();
if (args is ["--serve", var series, var mode])
{
    await using var test = new VirtualPlc(new("127.0.0.1",port,Udp:true,AllowWrites:mode=="VirtualWrite",IqR:series=="R"));
    test.Memory.Demo = true;
    test.Memory.Set("D100", 4321);
    test.Memory.Set("M100", 1);
    test.Fault = mode=="VirtualWrite" ? Fault.None : Enum.Parse<Fault>(mode);
    test.DelayMs = 500;
    test.Start();
    Console.WriteLine(port);
    await Console.In.ReadLineAsync();
    return;
}

// Exercise the same binding policy as Start without listening on a LAN interface.
{
    var modbusLan = Options.Parse(["serve","--protocol","modbus-tcp","--bind","192.168.1.10",
        "--peer","192.168.1.11","--port","1502"]).Server;
    var binding = VirtualPlc.ResolveBinding(modbusLan);
    Check(binding.Endpoint.ToString()=="192.168.1.10:1502" && binding.Peer.ToString()=="192.168.1.11"
        && !modbusLan.AllowWrites && modbusLan.Modbus!=null && VirtualPlc.ResolveBinding(modbusLan with {AllowWrites=true}).Equals(binding),
        "Modbus LAN peer and independent write permission");
    foreach (var invalid in new[] {
        modbusLan with { Address="0.0.0.0" }, modbusLan with { Address="127.0.0.1" }, modbusLan with { Address="::1" },
        modbusLan with { Address="192.0.2.1" }, modbusLan with { AllowedPeer=null }, modbusLan with { AllowedPeer="8.8.8.8" },
        modbusLan with { AllowedPeer=modbusLan.Address }, modbusLan with { Port=0 }, modbusLan with { Udp=true } })
    {
        try { VirtualPlc.ResolveBinding(invalid with {AllowWrites=true}); }
        catch (ArgumentException) { continue; }
        throw new Exception("Accepted invalid Modbus LAN binding");
    }
    Check(true,"Invalid Modbus LAN settings rejected");
    var edited = new ModbusMemory();
    Check(edited.TryEdit("holding:0",0,10) && !edited.TryEdit("holding:0",0,1) &&
        edited.Read("holding:0")[0]==10 && edited.Phase==1,"Reject stale local Modbus edits");
}

{
    var cells = new DeviceMemory();
    cells.SetMany(new Dictionary<string,ushort>{{@"UA\G800",1234},{"M1",1}});
    var copy = cells.Export();
    cells.Clear();
    cells.Replace(copy);
    Check(cells.Get(@"UA\G800")==1234 && cells.Get("M1")==1,"module project round trip");
    try { cells.Replace(new Dictionary<string,ushort>{{"D1",44},{"M1",2}}); throw new Exception("bad project"); }
    catch (ArgumentException) { Check(cells.Get("D1")==0 && cells.Get("M1")==1,"project rejection is atomic"); }

    var log=new ReadTrace();
    var request=Encoding.ASCII.GetBytes("5400ABCD000000FF03FF000018001004010000D*0001000001");
    var reply=Encoding.ASCII.GetBytes("D400ABCD000000FF03FF000008000004D2");
    log.Record(4,0,request,reply,Fault.None,"read");
    var entry=log.Snapshot(0).Single();
    var row=new CapturedFrame(entry.sequence,0,4,entry.request,entry.response,entry.mode,entry.reason).Describe(false);
    Check(row.Command.Contains("D100") && row.Kind.Contains("4E") && row.Code=="0000" &&
        log.Snapshot(1).Length==0,"4E capture cursor and ASCII frame analysis");
    var mb=new CapturedFrame(2,1,1,"0001000000060101000A0001","000100000003018104","None","injected").Describe(true);
    Check(mb.Command.Contains("10") && mb.Code.Contains("04"),"Modbus capture exception");
}

var local = OperatorInput.Connection(false,"","","5007",true,true,false,false,new());
Check(local.Address == "127.0.0.1" && !local.AllowWrites,"local profile");
var lan = OperatorInput.Connection(true,"192.168.1.4","192.168.1.7","5007",true,false,true,false,new());
Check(!lan.Udp && lan.AllowedPeer=="192.168.1.7" && lan.AllowWrites,"LAN profile");
Check(OperatorInput.ParseCsv(["Address,Value","d001,0x10","Xf,1"])["D1"]==16,"CSV");
try { OperatorInput.ParseCsv(["Address,Value","D1,0","D01,2"]); throw new Exception("duplicate accepted"); }
catch (FormatException) { Check(true,"duplicate rejected"); }

foreach (var option in new ServerOptions[]
{
    new("0.0.0.0",port), new("192.168.0.10",port), new("192.168.0.10",port,Udp:true,AllowedPeer:"192.168.0.2"),
    new("127.0.0.1",port,Tcp:false,Udp:true,AllowWrites:true)
})
{
    await using var denied = new VirtualPlc(option);
    try { denied.Start(); throw new Exception("unsafe listener"); }
    catch (ArgumentException) { Check(true,"binding policy"); }
}

const string cpu = "500000FFFF03000600100001010000";
const string word = "500000FFFF03000C00100001040000640000A80200";
const string write = "500000FFFF03001000100001140000640000A802003412CDAB";
const string bits = "500000FFFF03000C00100001040100640000900300";
const string setBits = "500000FFFF03000E001000011401006400009003001010";
await using (var closed = new VirtualPlc(new("127.0.0.1",port)))
{
    closed.Start();
    using var c = new TcpClient("127.0.0.1",port);
    Check((await Exchange(c,write))[0] != 0 && closed.Memory.Get("D100") == 0,"default deny");
}

await using var plc = new VirtualPlc(new("127.0.0.1",port,Udp:true,AllowWrites:true));
plc.Log += _ => throw new InvalidOperationException("closed log view");
plc.Start();
using var a = new TcpClient("127.0.0.1",port);
using var b = new TcpClient("127.0.0.1",port);
Check(Encoding.ASCII.GetString(await Exchange(a,cpu),2,16).Trim()=="Q06UDVCPU","CPU model");
Check((await Exchange(a,write)).SequenceEqual(Bytes("0000")),"virtual write");
Check((await Exchange(b,word)).SequenceEqual(Bytes("00003412CDAB")),"second client");
Check((await Exchange(a,setBits)).SequenceEqual(Bytes("0000")),"3 packed bits");
Check((await Exchange(b,bits)).SequenceEqual(Bytes("00001010")),"packed read");
Check((await Exchange(a,setBits[..^4]+"0020"))[0]!=0 && plc.Memory.Get("M100")==1,"atomic rejection");
Check((await Exchange(a,write.Replace("640000","FFFFFF")))[0]!=0,"address wrap");
Check((await Exchange(a,write.Replace("A80200","A80100")))[0]!=0,"count mismatch");
Check((await Exchange(a,write.Replace("FFFF03","FEFF03")))[0]!=0,"invalid route");
using var udp = new UdpClient();
udp.Connect(IPAddress.Loopback,port);
using var limit = new CancellationTokenSource(3000);
await udp.SendAsync(Bytes(write.Replace("3412","0000")));
Check((await udp.ReceiveAsync(limit.Token)).Buffer[9]!=0 && plc.Memory.Get("D100")==0x1234,"UDP deny");
await udp.SendAsync(Bytes(word));
Check((await udp.ReceiveAsync(limit.Token)).Buffer[11..].SequenceEqual(Bytes("3412CDAB")),"UDP read");
plc.Fault = Fault.Split;
Check((await Exchange(a,word)).Length == 6,"split reply");
plc.Fault = Fault.EndCode;
Check((await Exchange(a,word))[0] == 0x51,"end code");
try { plc.Memory.SetMany(new Dictionary<string,ushort> { ["D100"]=8, ["X0"]=2 }); throw new Exception("expected rejection"); }
catch (ArgumentException) { Check(plc.Memory.Get("D100")==0x1234,"atomic import"); }
plc.Memory.Clear();
plc.Memory.Demo = true;
Check(plc.Memory.Get("D0")==0x4548,"text demo");
await plc.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));
Check(plc.Clients == 0,"stop with clients");

var clock = new TestClock();
var servo = new ServoStation(ServoPreset.RD77MS2, clock);
Check(servo.LampsOn && servo.ReadBuffer(2417,1)[0] == 0x2014,"servo initial");
clock.Seconds = 2;
Check(!servo.LampsOn && servo.ReadX(0x20,1)[0] == 0,"servo toggle off");
clock.Seconds = 4;
Check(servo.LampsOn && servo.ReadX(0x20,1)[0] == 1,"servo toggle on");

foreach (var (frame, expected) in new[] {
    ("","disconnect"), ("D000","bad_length"), ("D00000FFFF03000300000020","bad_bits"),
    ("D00000FFFF03000300000011","bad_bits") })
{
    using var stream = new MemoryStream(Bytes(frame));
    var result = await McSimulator.Scenarios.Probe.Receive(stream,true,1,default);
    Check(result.Error == expected, $"probe {expected} {frame}");
}

Check(OperatorInput.Address(" sd0010 ")=="SD10" && OperatorInput.IsBit("SM0"),"special device input");
Check(OperatorInput.ParseCsv(["Address,Value","SD0,65535","SM12,1"])["SM12"]==1,"special CSV");
Check(OperatorInput.Address("SM16777215")=="SM16777215" && OperatorInput.Address("SD16777216",true)=="SD16777216","desktop address limits");
try { OperatorInput.Address("SD16777216"); throw new Exception("oversized SD address"); }
catch (FormatException) { Check(true,"desktop rejects 24-bit overflow"); }
var demoMemory = new DeviceMemory { Demo=true };
Check(demoMemory.Get("SD0")==0 && demoMemory.Get("SM0")==0,"stable diagnostic defaults");
await Scenario.Validate("""{"preset":"iqr-compat","steps":[]}""",draft:true);
try { await Scenario.Validate("""{"preset":"q","steps":[]}"""); throw new Exception("empty plan"); }
catch (FormatException) { Check(true,"empty draft cannot execute"); }
foreach (var sample in new[] {
    """{"op":"set","values":{"SD12":12,"SM400":1},"id":{"a":"name"}}""",
    """{"op":"expect","address":"SD12","values":[12,0],"timeoutMs":500}""",
    """{"op":"expect","address":"M5","error":"timeout","timeoutMs":150}""",
    """{"op":"wait","ms":50}""", """{"op":"clear"}""",
    """{"op":"coil","address":"M10","when":"X0 & !X1 | X3","block":"X2","delayMs":500}""",
    """{"op":"scan","ms":1}""",
    """{"op":"demo","enabled":false}""", """{"op":"mode","value":"on"}""",
    """{"op":"fault","value":"Delay","delayMs":200}""" })
{
    var node=JsonNode.Parse(sample)!.AsObject();
    Check(JsonNode.DeepEquals(node,StepFields.Decode(node).Encode(false,node)), "table round trip " + node["op"]);
}
try { new StepFields("set","SM1,SM01","1,0").Encode(false); throw new Exception("duplicate"); }
catch (FormatException) { Check(true,"table rejects duplicate address"); }
const string draft = """{"preset":"q","steps":[{"op":"expect","address":"D1","values":[7]}]}""";
foreach (var sample in new[] {
    """{"op":"set","values":{"coil:10":1,"holding:10":125}}""",
    """{"op":"failCoil","address":"coil:10"}""", """{"op":"failCoil","address":""}""",
    """{"op":"expect","address":"coil:10","error":"modbus_04"}""" })
{
    var node=JsonNode.Parse(sample)!.AsObject();
    Check(JsonNode.DeepEquals(node,StepFields.Decode(node).Encode(true,node)), "Modbus table " + node["op"]);
}
foreach (byte function in new byte[]{1,2})
{
    byte[] query=Bytes("000100000006010100000001");
    byte[] response=Bytes("00010000000401010181");
    query[7]=response[7]=function;
    var invalid=await Probe.ReceiveModbus(new MemoryStream(response),query,true,1,CancellationToken.None);
    Check(invalid.Error=="bad_bits","Modbus rejects nonzero padding FC"+function);
}
var large = JsonNode.Parse(draft)!.AsObject();
var extra = new JsonObject { ["op"]="clear", ["id"]="" };
large["steps"]!.AsArray().Insert(0,extra);
extra["id"]=new string('x',Scenario.MaxBytes-Encoding.UTF8.GetByteCount(large.ToJsonString()));
string compact=StepFields.Serialize(large);
await Scenario.Validate(compact);
Check(Encoding.UTF8.GetByteCount(compact)==Scenario.MaxBytes && JsonNode.DeepEquals(large,JsonNode.Parse(compact)),"table at exact byte limit");
extra["id"]=extra["id"]!.ToString()+"x";
try { await Scenario.Validate(StepFields.Serialize(large)); throw new Exception("oversized"); }
catch (FormatException) { Check(true,"table over byte limit"); }
var mismatch = await Scenario.Execute(draft);
Check(!mismatch.ok && mismatch.failed==1 && mismatch.results[0].actual.values![0]==0,"editor mismatch");
foreach (var block in new[] { """{"op":"wait","ms":30000}""", """{"op":"fault","value":"Drop"}""" })
{
    string json = """{"preset":"q","steps":[""" + block +
        """,{"op":"expect","address":"D1","values":[0],"timeoutMs":30000}]}""";
    using var cts = new CancellationTokenSource(200);
    int cancelPort = Port();
    try
    {
        await Scenario.Execute(json,cancelPort.ToString(),cts.Token).WaitAsync(TimeSpan.FromSeconds(4));
        throw new Exception("expected cancellation");
    }
    catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
    using var retry = new TcpListener(IPAddress.Loopback,cancelPort);
    retry.Start();
    Check(true,"cancel and release port");
}
if (args is ["--editor-files", var scratch])
{
    var dir = Directory.CreateDirectory(Path.Combine(scratch,Guid.NewGuid().ToString("N")));
    string rulesPath=Path.Combine(dir.CreateSubdirectory("rules").FullName,"delay.json");
    foreach (bool useRules in new[]{false,true})
    foreach (bool cancel in new[]{false,true})
    {
        int delay=cancel ? 5000 : 100;
        File.WriteAllText(rulesPath,$$"""{"faults":[{"address":"D100","count":2,"value":"Delay","delayMs":{{delay}}}]}""");
        var config=new ServerOptions("127.0.0.1",0) { Rules=useRules ? ReadRules.Load(rulesPath,false) : null };
        await using var delayed=new VirtualPlc(config);
        if (!useRules) { delayed.Fault=Fault.Delay; delayed.DelayMs=delay; }
        var log=new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        delayed.Log+=line=>log.TrySetResult(line);
        delayed.Start();
        using var socket=new TcpClient("127.0.0.1",delayed.BoundPort);
        await socket.GetStream().WriteAsync(Bytes(word));
        for (int i=0; i<200 && delayed.Requests==0; i++) await Task.Delay(5);
        if (cancel) await delayed.StopAsync();
        else await socket.GetStream().ReadExactlyAsync(new byte[15]).AsTask().WaitAsync(TimeSpan.FromSeconds(3));
        string line=await log.Task.WaitAsync(TimeSpan.FromSeconds(3));
        bool timing=cancel ? line.EndsWith("TX -") :
            line.Contains("TX D000") && double.Parse(line.Split(" Delay ")[1].Split(' ')[0])>=75;
        Check(timing,$"delay log rules={useRules} cancel={cancel}");
        if (useRules)
        {
            var page=System.Text.Json.JsonSerializer.SerializeToNode(delayed.Trace.Page(0,1))!;
            Check((page["entries"]![0]!["response"]==null)==cancel,"trace delivery");
        }
    }
    string path = Path.Combine(dir.FullName,"scenario.json");
    EditorFile.Write(path,draft,false);
    Check(Scenario.Load(path)==draft,"editor save and open");
    if (OperatingSystem.IsWindows())
    {
        using var locked = File.Open(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        try { EditorFile.Write(path,"{}",false); throw new Exception("expected sharing violation"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Check(Scenario.Load(path)==draft && dir.GetFiles().Length==1,"locked save preserves original");
        }
    }
    string reportPath = Path.Combine(dir.FullName,"report.json");
    EditorFile.Write(reportPath,System.Text.Json.JsonSerializer.Serialize(mismatch),true);
    using var savedReport = System.Text.Json.JsonDocument.Parse(File.ReadAllText(reportPath));
    Check(savedReport.RootElement.GetProperty("failed").GetInt32()==1,"report save");
}

sealed class TestClock : TimeProvider
{
    public long Seconds { get; set; }
    public override long GetTimestamp() => Seconds * TimestampFrequency;
}
