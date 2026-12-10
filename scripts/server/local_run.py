"""Local run paths, deployment and child ownership. No process is reopened by PID."""

import hashlib
import json
import os
from pathlib import Path
import re
import socket
import subprocess
import tempfile
import time
import uuid

ROOT = Path(__file__).resolve().parents[2]
RUNS = ROOT / "artifacts/server"
RESULTS = ROOT / "TestResults/server"
PROJECT = ROOT / "tests/AiNative.Server.Tests"
TEMPLATE = ROOT / "examples/server/GridGame/deployment.json"
ORDER = ("lobby-1", "auth-1", "worker-1", "worker-2", "gateway-1", "gateway-2")


def check_service_logs(run, services):
    # Auth issues <epoch UUID>.<64 hex digits>. Check the file directly without exporting a player credential.
    credential = re.compile(r"[0-9a-fA-F-]{36}\.[0-9a-fA-F]{64}")
    for service in services:
        name = service["serviceId"]
        events = set()
        for path in (run / "logs" / ("service-" + name)).glob("*.jsonl"):
            with path.open(encoding="utf-8") as stream:
                for line in stream:
                    if "resumeToken" in line or credential.search(line):
                        raise RuntimeError(f"{name} diagnostic log includes a credential")
                    entry = json.loads(line)
                    if entry["serviceId"] != name or entry["bootId"] != service["bootId"]:
                        raise RuntimeError(f"{name} log identity mismatch")
                    events.add(entry["event"])
        if not {"ready", "stopped"} <= events:
            raise RuntimeError(f"{name} lifecycle log incomplete")
        for line in (run / (name + ".stderr")).read_text(encoding="utf-8").splitlines():
            if json.loads(line).get("error") in ("LogLossSummary", "LogWriteFailed"):
                raise RuntimeError(f"{name} reported log loss")


def new_id():
    return time.strftime("%Y%m%d-%H%M%S") + "-" + uuid.uuid4().hex[:10]


def run_path(run_id, project=None):
    if not re.fullmatch(r"[a-zA-Z0-9][a-zA-Z0-9_-]{0,79}", run_id):
        raise ValueError("Invalid run ID")
    directory = project / "artifacts/server" if project is not None else RUNS
    return directory / run_id


def load(path):
    return json.loads(path.read_text(encoding="utf-8"))


def save(path, value):
    # Each reader sees a complete manifest, including during startup / cleanup.
    with tempfile.NamedTemporaryFile(mode="w", dir=path.parent, delete=False,
                                     encoding="utf-8") as file:
        json.dump(value, file, indent=2)
        file.write("\n")
    try:
        deadline = time.monotonic() + 2
        while True:
            try:
                os.replace(file.name, path)
                return
            except PermissionError:
                # Windows readers may briefly deny replacement of the open file.
                if time.monotonic() >= deadline:
                    raise
                time.sleep(0.02)
    finally:
        Path(file.name).unlink(missing_ok=True)


def build(project=None):
    if project is not None:
        for target in (project / "Runner", project / "Server", ROOT / "src/AiNative.Server.Host"):
            subprocess.run(["dotnet", "build", str(target), "--nologo"], cwd=project, check=True)
        return
    subprocess.run(["dotnet", "restore", str(PROJECT), "--locked-mode"], cwd=ROOT, check=True)
    subprocess.run(["dotnet", "build", str(PROJECT), "--no-restore"], cwd=ROOT, check=True)


def dll(name):
    parent = "examples" if name.startswith("AiNative.Examples") else "src"
    if name == "AiNative.Examples.GameServer":
        parent = "examples/server/GridGame"
    if name == "AiNative.Server.TestClient":
        parent = "tests"
    return ROOT / parent / name / "bin/Debug/net10.0" / (name + ".dll")


def project_deployment(project):
    config = load(project / "Server/deployment.local.json")
    runner = project / "Runner/bin/Debug/net10.0/Runner.dll"
    scenario = project / "Unity/Assets/StreamingAssets/game.scenario.json"
    description = json.loads(subprocess.check_output(
        ["dotnet", str(runner), "describe", "--scenario", str(scenario)], cwd=project))
    if description["code"] != "ScenarioDescribed":
        raise ValueError("Runner did not describe the game scenario")
    identity = description["data"]
    config["version"] = 1
    for service in config["services"]:
        if service["role"] == "game":
            service.update(gameId=identity["gameId"], gameVersion=str(identity["gameVersion"]),
                           configurationDigest=identity["configurationDigest"])
    return config


def provision(run, dynamic_ports, ports, game="grid-game", project=None):
    if project is None:
        config = load(TEMPLATE if game == "grid-game" else ROOT / "examples/server/PhysicsSandbox/deployment.json")
    else:
        config = project_deployment(project)
    services = {s["serviceId"]: s for s in config["services"]}
    if len(services) != len(config["services"]):
        raise ValueError("Duplicate service IDs")
    roles = [service["role"] for service in services.values()]
    if (roles.count("auth") != 1 or roles.count("lobby") != 1 or
            not {"auth", "lobby", "game", "gateway"} == set(roles)):
        raise ValueError("Expected one Auth, one Lobby, and at least one Worker and Gateway")
    for name, service in services.items():
        if (not re.fullmatch(r"[a-zA-Z0-9][a-zA-Z0-9_-]{0,63}", name) or
                service.pop("certificateIdentity", name) != name or service["address"] != "127.0.0.1"):
            raise ValueError("Local service identity and loopback address required")
        # The host pins the leaf certificate and checks both TLS usages.
        with tempfile.TemporaryDirectory(dir=run) as temporary:
            key = Path(temporary) / "private.pem"
            cert = Path(temporary) / "cert.pem"
            subprocess.run(["openssl", "req", "-config", os.devnull, "-x509", "-newkey", "rsa:2048", "-nodes",
                            "-keyout", str(key), "-out", str(cert), "-days", "2",
                            "-subj", "/CN=" + name, "-addext", "basicConstraints=critical,CA:FALSE",
                            "-addext", "keyUsage=critical,digitalSignature",
                            "-addext", "extendedKeyUsage=critical,serverAuth,clientAuth"],
                           check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            subprocess.run(["openssl", "pkcs12", "-export", "-inkey", str(key), "-in", str(cert),
                            "-out", str(run / (name + ".pfx")), "-passout", "pass:"], check=True)
            der = subprocess.check_output(["openssl", "x509", "-in", str(cert), "-outform", "DER"])
            service["certificateSha256"] = hashlib.sha256(der).hexdigest()
        field = "clientPort" if service["role"] == "gateway" else "internalPort"
        sock = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        ports[name] = sock
        if os.name == "nt":
            sock.setsockopt(socket.SOL_SOCKET, socket.SO_EXCLUSIVEADDRUSE, 1)
        sock.bind(("127.0.0.1", 0 if dynamic_ports else service[field]))
        sock.listen()
        service[field] = sock.getsockname()[1]
    save(run / "deployment.json", config)
    return services


class Child:
    def __init__(self, run, service, dotnet, room_evidence=False, project=None, free_play=False, arena_benchmark=False):
        self.name = service["serviceId"]
        role = service["role"]
        assembly = dll("AiNative.Examples.GameServer" if role == "game" else "AiNative.Server.Host")
        if role == "game" and project is not None:
            assembly = project / "Server/bin/Debug/net10.0/Server.dll"
        args = [dotnet, str(assembly), "--role", role, "--service", self.name,
                "--deployment", str(run / "deployment.json"), "--certificate",
                str(run / (self.name + ".pfx")), "--log-dir", str(run / "logs"), "--control-stdin"]
        if role == "game" and project is not None:
            args += ["--scenario", str(project / "Unity/Assets/StreamingAssets/game.scenario.json"),
                     "--seed", "42", "--room-settings", str(project / "Server/room.json")]
        elif role == "game":
            scenario = "physics.scenario.json" if service["gameId"] == "physics-sandbox" else "grid.scenario.json"
            args += ["--scenario", str(ROOT / "examples/data" / scenario), "--seed", "42"]
            if service["gameId"] == "physics-sandbox":
                args += ["--room-settings", str(ROOT / "examples/server/PhysicsSandbox/room.json")]
                if free_play:
                    args.append("--free-play")
                if arena_benchmark:
                    args.extend(["--arena-benchmark-file", str(run / ("authority-" + self.name + ".csv"))])
            if room_evidence:
                args += ["--evidence-dir", str(run / "rooms" / self.name)]
        self.log = run / (self.name + ".jsonl")
        with self.log.open("xb") as stdout, (run / (self.name + ".stderr")).open("xb") as stderr:
            self.process = subprocess.Popen(args, stdin=subprocess.PIPE, stdout=stdout, stderr=stderr,
                                            cwd=ROOT)
        self.identity = {"serviceId": self.name, "pid": self.process.pid, "executable": dotnet,
                         "assembly": str(assembly), "bootId": None}

    def wait_event(self, name, seconds):
        deadline = time.monotonic() + seconds
        with self.log.open("rb") as stream:
            while time.monotonic() < deadline:
                cursor = stream.tell()
                line = stream.readline()
                if line.endswith(b"\n"):
                    event = json.loads(line)
                    if event.get("Event") == name and event.get("ServiceId") == self.name:
                        boot = str(uuid.UUID(event["BootId"]))
                        if self.identity["bootId"] not in (None, boot):
                            raise RuntimeError(self.name + " boot identity changed")
                        if name == "ready" and not event.get("Ready"):
                            raise RuntimeError(self.name + " inconsistent Ready state")
                        self.identity["bootId"] = boot
                        return
                    continue
                stream.seek(cursor)
                if self.process.poll() is not None:
                    raise RuntimeError(f"{self.name} exited before {name} ({self.process.returncode})")
                time.sleep(0.05)
        raise TimeoutError(f"{self.name} {name} timeout")

    def send(self, command):
        if self.process.poll() is None:
            try:
                self.process.stdin.write((command + "\n").encode("ascii"))
                self.process.stdin.flush()
            except (BrokenPipeError, OSError):
                if self.process.poll() is None:
                    raise

    def stop(self):
        forced = False
        try:
            self.send("stop")
            self.process.wait(timeout=12)
        except (OSError, subprocess.TimeoutExpired):
            # Popen still owns this exact child and reaps only its own process.
            if self.process.poll() is None:
                forced = True
                self.process.kill()
            self.process.wait(timeout=12)
        finally:
            self.process.stdin.close()
        stopped = any(json.loads(line).get("Event") == "stopped"
                      for line in self.log.read_bytes().splitlines() if line.startswith(b"{"))
        return {"serviceId": self.name, "exitCode": self.process.returncode,
                "forced": forced, "clean": self.process.returncode == 0 and stopped and not forced}
