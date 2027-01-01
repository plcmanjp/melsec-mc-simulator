"""Usage: python scenario_smoke.py <scratch-directory> <path/to/vplc.exe>"""
import json
from pathlib import Path
import socket
import subprocess
import sys


def main():
    folder = Path(sys.argv[1])
    folder.mkdir()
    exe = sys.argv[2:]

    def run(data, code=0, *args):
        file = folder / "case.json"
        file.write_text(data if isinstance(data,str) else json.dumps(data), encoding="utf8")
        done = subprocess.run([*exe, "run", "--file", str(file), *args],
                              capture_output=True, timeout=8)
        assert done.returncode == code, (data,done)
        result = json.loads(done.stdout)
        assert result["ok"] == (code==0), result
        return result

    def case(*steps, preset="q"):
        return {"preset":preset, "steps":steps}

    for preset, address in [("q","D10"),("iqr","D16777216")]:
        steps = [{"op":"set","values":{address:65535,"M1":1,"M3":1}},
                 {"op":"expect","address":"M1","values":[1,0,1]}]
        for mode, error in [("Split",None), ("Drop","timeout"), ("Disconnect","disconnect"),
                            ("BadLength","bad_length"), ("EndCode","end_code_0051"), ("None",None)]:
            steps.extend([{"op":"fault","value":mode},
                          {"op":"expect","address":address,**({"error":error,"timeoutMs":300} if error else {"values":[65535]})}])
        result = run(case(*steps,preset=preset))
        assert result["passed"]==7 and result["status"]["writeRequests"]==0
        print("PASS",preset,"values, faults and recovery")
    for preset, head, bits in [("qd77ms4",800,[57920,1]), ("rd77ms2",2400,[7616,65534])]:
        run(case({"op":"mode","value":"on"},
                 {"op":"expect","address":f"U1\\G{head}","values":bits},preset=preset))
    timeout = {"op":"expect","address":"D1","error":"timeout","timeoutMs":100}
    good = {"op":"expect","address":"D1","values":[0]}
    coil = {"op":"coil","address":"M10","when":"X0 & !X1 | X3","block":"X2","delayMs":500}
    scan = {"op":"scan","ms":500}
    for preset in ("q","iqr","iqr-compat"):
        plan = json.loads((Path(__file__).parents[1]/"examples/logic.json").read_text(encoding="utf8"))
        result = run(dict(plan,preset=preset))
        assert result["passed"] == 6 and result["status"]["writeRequests"] == 0
        print("PASS",preset,"contact logic, 499/500 ms, interlock and reset")
    out = {"op":"expect","address":"M10","values":[0,1]}
    run(case(coil,dict(coil,address="M11",when="X0",delayMs=0),
             {"op":"set","values":{"X0":1}},{"op":"wait","ms":30},out,
             dict(scan,ms=499),out,{"op":"set","values":{"X0":0}},
             {"op":"set","values":{"X0":1}},dict(scan,ms=1),out,
             {"op":"clear"},dict(out,values=[0,0]),coil,dict(out,values=[0,0])))
    for steps in [
            [scan], [coil,dict(scan,ms=0)], [coil,dict(scan,ms=60001)],
            [coil,dict(coil,address="m010")], [coil,{"op":"set","values":{"M010":1}}],
            [coil,dict(coil,address="M1",when="M10")], [coil,dict(coil,address="X2")],
            [dict(coil,when="M11"),dict(coil,address="M11")],
            [dict(coil,when="M10")], [dict(coil,block="M10")], [dict(coil,address="D0")],
            [dict(coil,when="D0")], [dict(coil,when="X0 || X1")], [dict(coil,block="")],
            [dict(coil,delayMs=-1)], [dict(coil,delayMs=60001)], [dict(coil,when="X1000000")],
            [coil,{"op":"demo","enabled":True}], [{"op":"demo","enabled":True},coil]]:
        assert run(case(*steps,good),2)["error"] == "invalid_scenario"
    for preset in ("qd77ms4","rd77ms2","modbus-tcp"):
        assert "Step 1" in run(case(coil,good,preset=preset),2)["message"]
    print("PASS independent coils, clear, ordinary wait, malformed plans and preset restrictions")
    stress = run(case({"op":"fault","value":"Delay","delayMs":30000},*([timeout]*18),
                      {"op":"fault","value":"None"},good,dict(timeout,error="disconnect")),1)
    assert stress["passed"] == 19 and stress["results"][-1]["actual"]["values"] == [0]
    bad = dict(good,values=[9])
    result = run(case(bad,good),1)
    assert result["passed"]==result["failed"]==1 and result["results"][0]["actual"]["values"]==[0]
    for invalid in [case(),case({"op":"wait","ms":50}),case(dict(good,values=[])),
                    case(good,dict(good,error="timeout")),case(good,{"op":"stop"}),
                    case(good,{"op":"set","values":{"X1":2}}),case(dict(good,timeoutMs=-1)),
                    case(dict(good,ignore=True)),case(good,preset="invalid"),case(dict(good,address="M1",values=[2])),
                    case({"op":"set","values":{"D1":12}},good,preset="qd77ms4"),
                    dict(case(good),bind="0.0.0.0"),'{"preset":"q","preset":"iqr","steps":[]}']:
        assert run(invalid,2)["error"]=="invalid_scenario"
    with socket.socket() as held:
        held.bind(("127.0.0.1",0))
        held.listen()
        port = str(held.getsockname()[1])
        assert run(case(good,bad,{"op":"no_such_op"}),2,"--port",port)["error"]=="invalid_scenario"
        assert run(case(good),3,"--port",port)["error"]=="bind_failed"
    print("PASS servo, mismatch reporting, invalid input, preflight and port conflict")


if __name__=="__main__":
    main()
