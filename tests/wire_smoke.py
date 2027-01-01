"""MC wire-format fixtures. All clients use the child process's ephemeral loopback port."""
import socket
import sys
from cli_smoke import launch, call


def frame(body, ascii_mode, four, reply=False):
    if ascii_mode:
        prefix = ("D400" if reply else "5400") + "A57C0000" if four else ("D000" if reply else "5000")
        return (prefix + "00FF03FF00" + f"{len(body):04X}" + body).encode("ascii")
    first = ("D400" if reply else "5400") + "7CA50000" if four else ("D000" if reply else "5000")
    return bytes.fromhex(first+"00FFFF0300")+bytes([len(body)//2,0])+bytes.fromhex(body)


def take(sock, size):
    result = bytearray()
    while len(result)<size:
        part=sock.recv(size-len(result))
        if not part:
            raise EOFError("short MC response")
        result.extend(part)
    return bytes(result)


def run(exe):
    with launch(exe,"serve","--transport","both","--port","0") as (p,state):
        endpoint=("127.0.0.1",state["port"])
        call(p,"set",values={"D100":4660,"D101":65535,"M0":1,"M2":1,"ZR16":9,r"UA\G100":77})
        with socket.create_connection(endpoint,timeout=4) as tcp, socket.socket(socket.AF_INET,socket.SOCK_DGRAM) as udp:
            udp.settimeout(4)
            udp.connect(endpoint)
            for ascii_mode in (False,True):
                for four in (False,True):
                    cases=[
                        ("001004010000D 0001000002","00001234FFFF","100001040000640000A80200","00003412FFFF"),
                        ("001004010001M*0000000003","0000101","100001040100000000900300","00001010"),
                        ("001004010000ZR0000100001","00000009","100001040000100000B00100","00000900"),
                        ("00100401008000U00A000G*0001000000001","0000004D",
                         "1000010480000000640000AB00000A00F80100","00004D00"),
                        ("001014010000D*00010000010001","C059","100001140000640000A801000100","59C0"),
                    ]
                    for a,ar,b,br in cases:
                        query=frame(a if ascii_mode else b,ascii_mode,four)
                        expected=frame(ar if ascii_mode else br,ascii_mode,four,True)
                        tcp.sendall(query[:1])
                        tcp.sendall(query[1:]+query)
                        actual=take(tcp,2*len(expected))
                        assert actual==expected*2,(query,actual,expected)
                        udp.send(query)
                        assert udp.recv(4096)==expected
                    print("PASS", "4E" if four else "3E", "ASCII" if ascii_mode else "binary", "TCP/UDP")
        assert call(p,"get",address="D100")["values"]==[4660]
        trace=call(p,"trace",limit=100)
        assert trace["last"]==60 and not trace["lost"]
        assert call(p,"stop")["writeRequests"]==12

    with launch(exe,"serve","--port","0","--allow-writes") as (p,state):
        with socket.create_connection(("127.0.0.1",state["port"]),timeout=3) as tcp:
            for text,code in [("001014010000D*0001000002ABCDEF00","0000"),
                              ("001014010001M 0001000003101","0000"),
                              ("001014010000D*00010000020001","C059"),
                              ("001014010000D100010000010000","C059"),
                              ("001014010001M 0001000003102","C059")]:
                tcp.sendall(frame(text,True,True))
                expected=frame(code,True,True,True)
                assert take(tcp,len(expected))==expected
            invalid=bytearray(frame("100001140000640000A801000100",False,True))
            invalid[4]=1
            tcp.sendall(invalid)
            assert take(tcp,15)==frame("59C0",False,True,True)
            tcp.sendall(frame("100001140000660000A801000100",False,True))
            assert take(tcp,15)==frame("0000",False,True,True)
        assert call(p,"get",address="D100",count=3)["values"]==[0xabcd,0xef00,1]
        assert call(p,"get",address="M100",count=3)["values"]==[1,0,1]
        call(p,"stop")
    print("PASS 4E serial, write permission, malformed payload rejection and recovery")

    with launch(exe,"serve","--preset","iqr","--port","0") as (p,state):
        call(p,"set",values={r"U1\G100":7})
        with socket.create_connection(("127.0.0.1",state["port"]),timeout=3) as tcp:
            tcp.sendall(frame("00100401008200U0010000G***0000010000000001",True,False))
            expected=frame("00000007",True,False,True)
            assert take(tcp,len(expected))==expected
        call(p,"stop")
    print("PASS iQ-R ASCII module buffer")


if __name__=="__main__":
    run(sys.argv[1:])
