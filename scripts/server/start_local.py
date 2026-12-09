"""Start local server roles and print the path accepted by stop_local.py."""

import argparse
import os
from pathlib import Path
import shutil
import subprocess
import sys
import time

from local_run import Child, ROOT, build, load, new_id, provision, run_path, save
from stop_local import stop


def supervise(run, dynamic_ports, room_evidence=False, game="grid-game", project=None, free_play=False, arena_benchmark=False):
    # A run directory and its supervisor claim are single-use, even after failure.
    (run / "supervisor.lock").touch(exist_ok=False)
    children = {}
    services = {}
    ports = {}
    records = []
    state = {"runId": run.name, "state": "starting", "services": [], "shutdown": records}

    def ordered(*roles):
        return [name for role in roles for name, item in services.items() if item["role"] == role]

    def publish():
        state["services"] = [child.identity for child in children.values()]
        save(run / "manifest.json", state)

    try:
        publish()
        services = provision(run, dynamic_ports, ports, game, project)
        dotnet = str(Path(shutil.which("dotnet") or "dotnet").resolve(strict=True))
        for name in ordered("lobby", "auth", "game", "gateway"):
            if (run / "cancel-start").exists():
                raise RuntimeError("Startup cancelled")
            ports.pop(name).close()
            child = Child(run, services[name], dotnet, room_evidence, project, free_play, arena_benchmark)
            children[name] = child
            publish()
            child.wait_event("ready", 30)
        if any(child.process.poll() is not None for child in children.values()):
            raise RuntimeError("Role exited during startup")
        if (run / "cancel-start").exists():
            raise RuntimeError("Startup cancelled")
        state["state"] = "ready"
        publish()
        request_path = run / "stop-request.json"
        while True:
            if request_path.exists():
                try:
                    request = load(request_path)
                except ValueError:
                    request = {}
                if not isinstance(request, dict):
                    request = {}
                # Compare against retained child handles and observed boot identities, not an OS PID lookup.
                expected = [child.identity for child in children.values()]
                if request.get("runId") == run.name and request.get("services") == expected:
                    break
                request_path.unlink()
                save(run / "stop-rejected.json", {"requestId": request.get("requestId")})
            if any(children[name].process.poll() is not None for name in ordered("auth", "lobby")):
                raise RuntimeError("Control role exited; stopping the remaining epoch")
            time.sleep(0.1)
    except Exception as error:
        state["error"] = f"{type(error).__name__}: {error}"
    finally:
        for port in ports.values():
            port.close()
        state["state"] = "stopping"
        try:
            publish()
        except OSError as error:
            state.setdefault("error", f"Could not publish stopping status: {error}")
        # Keep control links live while the directory stops allocating and rooms release.
        state["admissionBarriers"] = []
        for name in ordered("gateway", "lobby"):
            command, event = (("drain", "client-draining") if services[name]["role"] == "gateway"
                              else ("quiesce", "allocation-draining"))
            if name in children and children[name].process.poll() is None and children[name].identity["bootId"]:
                try:
                    children[name].send(command)
                    children[name].wait_event(event, 5)
                    state["admissionBarriers"].append({"serviceId": name, "event": event})
                except Exception as error:
                    state.setdefault("error", f"{name} {command} failed: {error}")
        for name in ordered("game", "gateway", "auth", "lobby"):
            if name in children:
                try:
                    records.append(children[name].stop())
                except Exception as error:
                    records.append({"serviceId": name, "clean": False, "error": str(error)})
        for certificate in run.glob("*.pfx"):
            certificate.unlink()
        ok = "error" not in state and len(records) == len(services) and all(row["clean"] for row in records)
        state["state"] = "stopped" if ok else "failed"
        publish()
    return 0 if ok else 1


def start(run_id, dynamic_ports=False, no_build=False, room_evidence=False, game="grid-game", project=None, free_play=False, arena_benchmark=False):
    run = run_path(run_id, project)
    run.mkdir(mode=0o700, parents=True, exist_ok=False)
    if not no_build:
        build(project)
    args = [sys.executable, str(Path(__file__).resolve()), "--supervise", "--run-id", run.name, "--game", game]
    if project is not None:
        args += ["--project", str(project)]
    if dynamic_ports:
        args.append("--dynamic-ports")
    if free_play:
        args.append("--free-play")
    if arena_benchmark:
        args.append("--arena-benchmark")
    if room_evidence:
        args.append("--room-evidence")
    flags = subprocess.CREATE_NO_WINDOW | subprocess.CREATE_NEW_PROCESS_GROUP if os.name == "nt" else 0
    with (run / "supervisor.log").open("xb") as log:
        manager = subprocess.Popen(args, cwd=ROOT, stdin=subprocess.DEVNULL, stdout=log, stderr=log,
                                   creationflags=flags, start_new_session=os.name != "nt")
    manifest = run / "manifest.json"
    try:
        deadline = time.monotonic() + 210
        while time.monotonic() < deadline:
            if manifest.exists():
                state = load(manifest)
                if state["state"] == "ready":
                    return manifest
                if state["state"] == "failed":
                    raise RuntimeError(f"Startup failed; see {manifest}: {state.get('error', 'unclean shutdown')}")
            if manager.poll() is not None:
                raise RuntimeError(f"Supervisor exited ({manager.returncode}); see {run}")
            time.sleep(0.1)
        raise TimeoutError(f"Startup timed out; see {run}")
    except BaseException:
        # The supervisor may publish Ready concurrently with cancellation. Once Ready, it
        # accepts only the normal stop request carrying its observed child identities.
        (run / "cancel-start").touch()
        deadline = time.monotonic() + 210
        while manager.poll() is None:
            if manifest.exists() and load(manifest)["state"] == "ready":
                stop(manifest, project)
                break
            if time.monotonic() >= deadline:
                raise TimeoutError(f"Startup cancellation has not completed; see {manifest}")
            time.sleep(0.1)
        manager.wait(timeout=15)
        raise


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--run-id", default=new_id())
    parser.add_argument("--dynamic-ports", action="store_true", help="reserve isolated loopback ports")
    parser.add_argument("--no-build", action="store_true", help="use existing Debug/net10.0 assemblies")
    parser.add_argument("--room-evidence", action="store_true", help="record Worker replay and network trace for each room")
    parser.add_argument("--arena-benchmark", action="store_true", help="fix the arena seed and record each authoritative step")
    parser.add_argument("--free-play", action="store_true", help="run the two-player PhysicsSandbox free-play scenario")
    parser.add_argument("--project", type=lambda path: Path(path).resolve())
    parser.add_argument("--game", choices=("grid-game", "physics-sandbox"), default="grid-game")
    parser.add_argument("--supervise", action="store_true", help=argparse.SUPPRESS)
    args = parser.parse_args()
    if args.supervise:
        sys.exit(supervise(run_path(args.run_id, args.project), args.dynamic_ports, args.room_evidence, args.game,
                           args.project, args.free_play, args.arena_benchmark))
    print(start(args.run_id, args.dynamic_ports, args.no_build, args.room_evidence, args.game, args.project, args.free_play, args.arena_benchmark))
