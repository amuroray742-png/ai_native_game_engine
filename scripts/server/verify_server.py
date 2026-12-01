"""Exercise a fresh six-role run, verify its shutdown, and run the server suite with evidence."""

import argparse
import json
import math
import os
import platform
import subprocess
import sys
import time
import uuid
import xml.etree.ElementTree as ET

from local_run import ORDER, PROJECT, RESULTS, ROOT, check_service_logs, dll, load, new_id, run_path, save
from start_local import start
from stop_local import stop


def check_shutdown(records, barriers):
    if len(records) != len(ORDER) or {row["serviceId"] for row in records} != set(ORDER):
        raise RuntimeError("Incomplete shutdown records")
    if any(row["clean"] is not True or row["forced"] is not False or row["exitCode"] != 0 for row in records):
        raise RuntimeError("A role did not exit cleanly")
    expected = [("gateway-1", "client-draining"), ("gateway-2", "client-draining"),
                ("lobby-1", "allocation-draining")]
    if [(row["serviceId"], row["event"]) for row in barriers] != expected:
        raise RuntimeError("Incomplete admission barriers")


def check_required_cases(trx):
    expected = [
        "Integration.ServerFaultProcessTests.LostWorkerEndsOnlyItsRoomsAndReplacementStartsFresh",
        'Integration.ServerFaultProcessTests.RestartAfterControlLossFencesOldTokenAndRoom(control: "auth-1")',
        'Integration.ServerFaultProcessTests.RestartAfterControlLossFencesOldTokenAndRoom(control: "lobby-1")',
        "Integration.ServerFaultProcessTests.FullWorkersRejectNewRoomThenAdmitAfterPreviousRoomCloses",
        "Integration.WorkerPartitionTests.UnreconciledWorkerExitsAndOtherWorkerStillAcceptsRooms",
        "Integration.WorkerPartitionTests.SameWorkerResumesOnlyAfterReconciliationAndRetainsCommandSequence",
        "Performance.GridLoadTests.SteppedRoomsMixedReadersAndConcurrentRecoveryPreserveResults",
        "Performance.TransportLoadTests.FullHotRouteLeavesCapacityForSparseRouteAndControlAcrossMutualTls",
        "Performance.RoomTurnoverTests.OneThreadWorkersRecycleRoomsThroughoutMeasuredWindow",
    ]
    passed = [entry.attrib["testName"] for entry in trx.findall(".//{*}UnitTestResult")
              if entry.attrib["outcome"] == "Passed"]
    for case in expected:
        if passed.count("AiNative.Server.Tests." + case) != 1:
            raise RuntimeError(f"Missing or duplicate successful S5 case: {case}")
    return expected


def check_percentiles(measurement, samples):
    values = [measurement[key] for key in ("p50Ms", "p95Ms", "p99Ms")]
    if (samples <= 0 or measurement["samples"] != samples or not all(map(math.isfinite, values))
            or not 0 <= values[0] <= values[1] <= values[2]):
        raise RuntimeError("Invalid sample count or latency percentiles")


def check_performance(evidence):
    transport = load(evidence / "s5-transport.json")["measurements"]
    if not transport["rounds"]:
        raise RuntimeError("Missing TLS load measurements")
    for row in transport["rounds"]:
        check_percentiles(row["fromWriterStartToReceive"], row["admitted"])
        if row["framedBytes"] <= 0 or not math.isfinite(row["framedBytesPerSecond"]) or row["framedBytesPerSecond"] <= 0:
            raise RuntimeError("Invalid TLS throughput")
    grid = load(evidence / "s5-grid-load.json")["measurements"]
    if not grid["phases"] or set(grid["roles"]) != set(ORDER):
        raise RuntimeError("Missing measured game phases or roles")
    for operation in ("login", "create", "join", "move", "retry", "reconnectToBaseline", "leave"):
        check_percentiles(grid["outcomes"][operation], grid["expected"][operation])
    turnover = load(evidence / "s5-room-turnover.json")["measurements"]
    if turnover["completedCycles"] != turnover["plannedCycles"] or set(turnover["roles"]) != set(ORDER):
        raise RuntimeError("Incomplete room turnover measurement")
    check_percentiles(turnover["createToLeaveMs"], turnover["completedCycles"])
    return ["s5-transport.json", "s5-grid-load.json", "s5-room-turnover.json"]


def check_identity_rejection(run, state):
    request_id = uuid.uuid4().hex
    identities = [dict(service) for service in state["services"]]
    identities[0]["bootId"] = str(uuid.uuid4())
    save(run / "stop-request.json", {"runId": run.name, "requestId": request_id, "services": identities})
    deadline = time.monotonic() + 5
    rejected = run / "stop-rejected.json"
    while time.monotonic() < deadline:
        if rejected.exists() and load(rejected)["requestId"] == request_id:
            return
        time.sleep(0.05)
    raise RuntimeError("Supervisor did not reject the stale boot identity")


def check_public_client(run):
    config = load(run / "deployment.json")
    gateway = next(item for item in config["services"] if item["serviceId"] == "gateway-1")
    commands = [
        {"op": "connect", "host": gateway["address"], "port": gateway["clientPort"]},
        {"op": "hello", "requestId": "verify-login", "resume": False},
        {"op": "receive"},
        {"op": "send", "type": "CreateRoom", "requestId": "verify-create",
         "payload": {"gameId": "grid-game", "gameVersion": "1"}},
        {"op": "receive"},
        {"op": "disconnect"}
    ]
    result = subprocess.run(["dotnet", str(dll("AiNative.Server.TestClient"))], cwd=ROOT,
                            input="".join(json.dumps(command) + "\n" for command in commands),
                            text=True, capture_output=True, timeout=45, check=True)
    responses = [json.loads(line) for line in result.stdout.splitlines()]
    if len(responses) != len(commands) or not all(item.get("ok") for item in responses):
        raise RuntimeError("Public test client failed")
    welcome, snapshot = responses[2]["message"], responses[4]["message"]
    if (welcome["type"], welcome["requestId"]) != ("Welcome", "verify-login"):
        raise RuntimeError("Wrong login response")
    if (snapshot["type"], snapshot["requestId"], snapshot["payload"]["seat"]) != ("RoomSnapshot", "verify-create", 0):
        raise RuntimeError("Room creation did not return the creator's baseline")
    return {"gateway": gateway["serviceId"], "login": welcome["type"], "create": snapshot["type"]}


def verify(run_id, no_build):
    run = run_path(run_id)
    evidence = RESULTS / run_id
    evidence.mkdir(mode=0o700, parents=True, exist_ok=False)
    began = time.monotonic()
    report = {"runId": run_id, "system": platform.platform(), "passed": False}
    try:
        manifest = start(run_id, dynamic_ports=True, no_build=no_build)
        try:
            state = load(manifest)
            report["ready"] = [service["serviceId"] for service in state["services"]]
            if report["ready"] != list(ORDER):
                raise RuntimeError("Incomplete topology")
            check_identity_rejection(run, state)
            report["staleBootStopRejected"] = True
            report["publicClient"] = check_public_client(run)
        finally:
            report["shutdown"] = stop(manifest)
            report["admissionBarriers"] = load(manifest)["admissionBarriers"]
            check_shutdown(report["shutdown"], report["admissionBarriers"])
        check_service_logs(run, state["services"])
        report["serviceLogsVerified"] = True
        env = os.environ.copy()
        env["AINATIVE_SERVER_EVIDENCE"] = str(evidence)
        with (evidence / "server-tests.log").open("xb") as log:
            subprocess.run(["dotnet", "test", str(PROJECT), "--no-build", "--no-restore",
                            "--logger", "trx;LogFileName=server.trx", "--results-directory", str(evidence)],
                           cwd=ROOT, env=env, stdout=log, stderr=subprocess.STDOUT, check=True)
        trx = ET.parse(evidence / "server.trx")
        counters = trx.find(".//{*}Counters").attrib
        report["tests"] = {key: int(counters[key]) for key in ("total", "passed", "failed", "notExecuted")}
        if report["tests"]["total"] == 0 or report["tests"]["passed"] != report["tests"]["total"]:
            raise RuntimeError("Server suite did not pass in full")
        report["requiredCases"] = check_required_cases(trx)
        report["performanceFiles"] = check_performance(evidence)
        report["passed"] = True
    except Exception as error:
        report["error"] = f"{type(error).__name__}: {error}"
    finally:
        report["elapsedSeconds"] = round(time.monotonic() - began, 3)
        save(evidence / "summary.json", report)
    print(evidence / "summary.json")
    return 0 if report["passed"] else 1


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--run-id", default=new_id())
    parser.add_argument("--no-build", action="store_true")
    args = parser.parse_args()
    sys.exit(verify(args.run_id, args.no_build))
