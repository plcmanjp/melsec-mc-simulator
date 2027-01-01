using McSimulator.Scenarios;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace McSimulator.Desktop;

// A row remains one atomic operation even when it sets several devices.
internal sealed record StepFields(string Kind, string Address="", string Value="", string Milliseconds="", string Block="")
{
    internal static readonly Dictionary<string,string> Labels = new()
    {
        ["set"]="값 설정", ["expect"]="값 비교", ["error"]="오류 비교", ["wait"]="대기",
        ["coil"]="조건 코일", ["scan"]="가상 시간 진행",
        ["fault"]="장애 모의", ["mode"]="램프 전환", ["demo"]="데모 설정", ["clear"]="메모리 초기화", ["failCoil"]="FC01 실패 설정"
    };

    internal static string Serialize(JsonObject candidate)
    {
        var lines = candidate["steps"]!.AsArray().Select(step => "    "+step!.ToJsonString());
        string json = "{\n  \"preset\": "+candidate["preset"]!.ToJsonString()+
            ",\n  \"steps\": [\n"+string.Join(",\n",lines)+"\n  ]\n}";
        if (System.Text.Encoding.UTF8.GetByteCount(json)<=Scenario.MaxBytes) return json;
        // Avoid rejecting an otherwise valid document just because of display whitespace.
        return candidate.ToJsonString(new JsonSerializerOptions { Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    public static StepFields Decode(JsonObject item)
    {
        string Get(string key) => item[key]?.ToString() ?? "";
        var op = Get("op");
        switch (op)
        {
            case "set":
                var pairs = item["values"]!.AsObject();
                return new(op,string.Join(", ",pairs.Select(x=>x.Key)),string.Join(", ",pairs.Select(x=>x.Value)));
            case "expect":
                return item.ContainsKey("error")
                    ? new("error",Get("address"),Get("error"),Get("timeoutMs"))
                    : new(op,Get("address"),string.Join(", ",item["values"]!.AsArray()),Get("timeoutMs"));
            case "mode": return new(op,"",Get("value").ToLowerInvariant());
            case "fault": return new(op,"",Enum.Parse<Fault>(Get("value"),true).ToString(),Get("delayMs"));
            case "demo": return new(op,"",item["enabled"]!.GetValue<bool>() ? "true" : "false");
            case "coil": return new(op,Get("address"),Get("when"),Get("delayMs"),Get("block"));
            case "wait" or "scan": return new(op,"","",Get("ms"));
            case "failCoil": return new(op,Get("address"));
            case "clear": return new(op);
            default: throw new FormatException("지원하지 않는 단계입니다.");
        }
    }

    private static int Number(string text)
    {
        if (!int.TryParse(text.Trim(),NumberStyles.None,CultureInfo.InvariantCulture,out var value))
            throw new FormatException("숫자는 0 이상의 십진 정수로 입력하세요.");
        return value;
    }

    public JsonObject Encode(bool modbus,JsonObject? original=null)
    {
        var item = new JsonObject { ["op"]=Kind=="error" ? "expect" : Kind };
        if (original?.ContainsKey("id")==true && Kind is not ("expect" or "error" or "wait"))
            item["id"]=original["id"]?.DeepClone();
        if (Kind is "set" or "expect" or "error" && string.IsNullOrWhiteSpace(Address))
            throw new FormatException("주소를 입력하세요.");
        var values = Value.Split(',',StringSplitOptions.TrimEntries);
        switch (Kind)
        {
            case "set":
                var keys = Address.Split(',',StringSplitOptions.TrimEntries);
                if (keys.Length!=values.Length) throw new FormatException("주소 개수와 값 개수를 맞추세요.");
                var map = new JsonObject();
                for (int i=0;i<keys.Length;i++)
                {
                    string key = modbus ? ModbusMemory.Normalize(keys[i]) : Device.Parse(keys[i]).ToString();
                    int n = Number(values[i]);
                    if (n>65535 || (modbus ? ModbusMemory.IsBit(key) : Device.Parse(key).IsBit) && n>1)
                        throw new FormatException("비트는 0 또는 1, 워드는 0~65535로 입력하세요.");
                    if (!map.TryAdd(key,n)) throw new FormatException("주소가 중복되었습니다.");
                }
                item["values"]=map;
                break;
            case "expect" or "error":
                item["address"]=modbus ? ModbusMemory.Normalize(Address) : Address.Trim();
                if (Kind=="error") item["error"]=Value;
                else item["values"]=JsonSerializer.SerializeToNode(values.Select(Number).ToArray());
                if (Milliseconds.Length>0) item["timeoutMs"]=Number(Milliseconds);
                break;
            case "fault" or "mode":
                item["value"]=Value;
                if (Kind=="fault" && Value=="Delay" && Milliseconds.Length>0)
                    item["delayMs"]=Number(Milliseconds);
                break;
            case "coil":
                item["address"]=Address.Trim();
                item["when"]=Value.Trim();
                if (!string.IsNullOrWhiteSpace(Block)) item["block"]=Block.Trim();
                if (Milliseconds.Length>0) item["delayMs"]=Number(Milliseconds);
                break;
            case "wait" or "scan": item["ms"]=Number(Milliseconds); break;
            case "demo": item["enabled"]=bool.Parse(Value); break;
            case "failCoil":
                var coil = string.IsNullOrWhiteSpace(Address) ? "" : ModbusMemory.Normalize(Address);
                if (coil.Length>0 && !coil.StartsWith("coil:",StringComparison.Ordinal))
                    throw new FormatException("FC01 실패 주소에는 Coil만 지정할 수 있습니다.");
                item["address"]=coil;
                break;
            case "clear": break;
            default: throw new FormatException("단계를 선택하세요.");
        }
        return item;
    }
}
