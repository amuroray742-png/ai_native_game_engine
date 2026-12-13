"""Exercise the real session protocol and retain plain v2 inputs for every failure."""
import argparse
from collections import Counter
from contextlib import contextmanager
import hashlib
import json
import math
from pathlib import Path
import random
import statistics
import subprocess
import sys
import threading

from agent_policies import Finding, check_observation, choose, outcome, require

ROOT = Path(__file__).resolve().parents[1]
EXAMPLES = ROOT / "examples/AiNative.Examples.Runner/bin/Debug/net10.0/AiNative.Examples.Runner.dll"


def dump(path, value):
    with path.open("x", encoding="utf-8") as output:
        json.dump(value, output, indent=2, allow_nan=False)


@contextmanager
def session(runner, scenario, seed, evidence):
    with subprocess.Popen(["dotnet", str(runner), "session", "--scenario", str(scenario), "--seed", str(seed)],
                          stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True, encoding="utf-8") as process:
        watchdog = threading.Timer(180, process.kill)
        watchdog.start()

        def request(op, **params):
            evidence["request"] = op
            try:
                process.stdin.write(json.dumps({"op": op, **params}) + "\n")
                process.stdin.flush()
                line = process.stdout.readline()
            except (BrokenPipeError, OSError) as error:
                raise Finding("RunnerStopped/" + op) from error
            require(line, "RunnerStopped/" + op)
            try:
                response = json.loads(line)
            except ValueError as error:
                raise Finding("InvalidResponse/" + op) from error
            require(response.get("ok"), op + "/" + response.get("code", "InvalidResponse"))
            evidence.pop("request")
            return response["data"]

        try:
            yield request
            request("exit")
            require(process.wait() == 0, "RunnerExit")
        finally:
            watchdog.cancel()
            if process.poll() is None:
                process.kill()


def play(runner, scene, settings, frames, evidence, *, generate=False, restore=False):
    seed = settings["seed"]
    rng = random.Random(seed)
    digest = hashlib.sha256()
    with session(runner, scene, seed, evidence) as ask:
        description = ask("describe")
        if not description["actions"]:
            raise ValueError("Game must implement IGameActions")
        game = description["game"]["id"]
        config = description["configuration"]
        view = ask("observe")
        evidence.update(snapshot=ask("save"), tick=0, observation=view)
        check_observation(game, config, view, settings["invariant"])
        count = settings["ticks"] if generate else len(frames)
        for index in range(count):
            if restore and index == count // 2:
                evidence["snapshot"] = ask("save")
                require(ask("restore") == view, "RestoreObservation")
            commands = ask("actions")["commands"]
            if generate:
                if not commands:
                    break
                frames.append(choose(rng, settings["policy"], game, view, commands))
            moves = frames[index]
            if not generate:
                require(all(move in commands for move in moves), "IllegalCandidate")
            for move in moves:
                ask("submit", command=move)
            data = ask("advance")
            view = data["observation"]
            evidence.update(tick=index + 1, observation=view)
            receipts = data["result"]["inputs"]
            require(len(receipts) == len(moves), "ReceiptCount")
            for receipt in receipts:
                require(receipt["accepted"], "LegalActionRejected/" + str(receipt["error"]))
            require(int(data["result"]["tick"]) == index + 1, "TickSequence")
            check_observation(game, config, view, settings["invariant"])
            digest.update(json.dumps(data, sort_keys=True, allow_nan=False).encode())
            if generate and outcome(game, view) is not None:
                break
        # A failed query can occur after the last completed tick and has no v2 input of its own.
        if not generate and settings.get("trailingQuery") and not restore:
            ask("actions")
        final = ask("save")
        return {"seed": seed, "ticks": count if not generate else len(frames),
                "outcome": outcome(game, view), "stateHash": final["stateHash"], "traceHash": digest.hexdigest()}


def evaluate(runner, scene, settings, frames, *, generate=False):
    evidence = {}
    try:
        result = play(runner, scene, settings, frames, evidence, generate=generate)
        if settings["continuity"]:
            resumed = play(runner, scene, settings, frames, evidence, restore=True)
            require(result == resumed, "ContinuationMismatch")
        return result, None
    except Finding as error:
        if generate and evidence.get("request") == "actions" and evidence.get("tick") == len(frames):
            settings["trailingQuery"] = True
        return None, {"signature": str(error), **evidence}


def operations(frames):
    for frame in frames:
        for move in frame:
            yield {"op": "submit", "command": move}
        yield {"op": "advance"}


def save_bundle(path, runner, scene, settings, frames, failure):
    path.mkdir(parents=True, exist_ok=False)
    (path / "scenario.json").write_bytes(scene.read_bytes())
    dump(path / "commands.json", {"formatVersion": 2, "operations": list(operations(frames))})
    if "snapshot" in failure:
        dump(path / "checkpoint.json", failure["snapshot"])
    report = {k: v for k, v in failure.items() if k != "snapshot"}
    report.update(settings=settings, runnerSha256=hashlib.sha256(runner.read_bytes()).hexdigest(),
                  scenarioSha256=hashlib.sha256(scene.read_bytes()).hexdigest())
    # Keep the original evidence even when collecting a full replay fails or times out.
    report["replayRecorded"] = False
    dump(path / "failure.json", report)
    try:
        result = subprocess.run(["dotnet", str(runner), "run", "--scenario", str(path / "scenario.json"),
                                 "--seed", str(settings["seed"]), "--commands", str(path / "commands.json"),
                                 "--replay-out", str(path / "replay.json")], capture_output=True, timeout=30)
    except (OSError, subprocess.TimeoutExpired) as error:
        (path / "runner-error.txt").write_text(str(error), encoding="utf-8")
        return
    report["replayRecorded"] = result.returncode == 0
    if result.returncode:
        (path / "runner-error.txt").write_bytes(result.stderr + result.stdout)
    dump(path / "updated.json", report)
    (path / "updated.json").replace(path / "failure.json")


def reduce_frames(frames, reproduces, budget):
    # Delta debugging on complete ticks. Never split a batch into a pending command queue.
    size, attempts = 2, 0
    while frames and attempts < budget:
        step = math.ceil(len(frames) / size)
        for start in range(0, len(frames), step):
            candidate = frames[:start] + frames[start + step:]
            attempts += 1
            if reproduces(candidate):
                frames = candidate
                size = max(2, size - 1)
                break
            if attempts >= budget:
                return frames, attempts
        else:
            if size >= len(frames):
                break
            size = min(size * 2, len(frames))
    return frames, attempts


def replay_failure(args, runner):
    report = json.loads((args.bundle / "failure.json").read_bytes())
    settings = report["settings"]
    scene = args.bundle / "scenario.json"
    if hashlib.sha256(scene.read_bytes()).hexdigest() != report["scenarioSha256"]:
        raise ValueError("Scenario differs from the original failure")
    frames, pending = [], []
    for op in json.loads((args.bundle / "commands.json").read_bytes())["operations"]:
        if op["op"] == "submit":
            pending.append(op["command"])
        elif op["op"] == "advance":
            frames.append(pending)
            pending = []
        else:
            raise ValueError("Unknown operation")
    if pending:
        raise ValueError("Unprocessed commands")

    def reproduce(candidate):
        _, failure = evaluate(runner, scene, settings, candidate)
        return failure if failure and failure["signature"] == report["signature"] else None

    original = len(frames)
    if not reproduce(frames):
        raise ValueError("Original failure did not reproduce")
    attempts = 0
    if args.action == "shrink":
        frames, attempts = reduce_frames(frames, reproduce, args.budget)
        confirmed = reproduce(frames)
        if not confirmed:
            raise ValueError("Reduced failure did not reproduce consistently")
        save_bundle(args.output, runner, scene, settings, frames, confirmed)
    print(json.dumps({"reproduced": report["signature"], "originalTicks": original, "ticks": len(frames),
                      "attempts": attempts, "sameRunner": report["runnerSha256"] == hashlib.sha256(runner.read_bytes()).hexdigest()}))


def batch(args, runner):
    if not 1 <= args.seeds <= 10000 or not 1 <= args.ticks <= 100000 or not 0 <= args.seed <= 2**64 - args.seeds:
        raise ValueError("Expected 1..10000 seeds, 1..100000 ticks and UInt64 seed values")
    invariant = args.invariant
    if invariant is not None:
        if (not isinstance(invariant, dict) or not isinstance(invariant.get("path"), list)
                or not set(invariant).intersection(("min", "max")) or set(invariant) - {"path", "min", "max"}
                or any(type(x) not in (int, str) for x in invariant["path"])
                or any(type(v) not in (int, float) or not math.isfinite(v) for k, v in invariant.items() if k != "path")):
            raise ValueError('Use an observation bound such as {"path":["turnIndex"],"max":10}')
    args.output.mkdir(parents=True, exist_ok=False)
    games = []
    summary = {"action": args.action, "policy": args.policy, "games": games, "passed": False,
               "scenarioSha256": hashlib.sha256(args.scenario.read_bytes()).hexdigest(), "tickLimit": args.ticks}
    for seed in range(args.seed, args.seed + args.seeds):
        settings = {"seed": seed, "ticks": args.ticks, "policy": args.policy, "invariant": invariant,
                    "continuity": args.action == "fuzz"}
        frames = []
        result, failure = evaluate(runner, args.scenario, settings, frames, generate=True)
        if failure:
            original = args.output / "failure"
            summary.update(signature=failure["signature"], failedSeed=seed)
            dump(args.output / "summary.json", summary)
            save_bundle(original, runner, args.scenario, settings, frames, failure)
            if args.budget and not failure["signature"].startswith("RunnerStopped/"):
                print("Reducing " + str(original), file=sys.stderr)
                replay_failure(argparse.Namespace(action="shrink", bundle=original, budget=args.budget,
                                                  output=args.output / "reduced"), runner)
            raise Finding(failure["signature"] + " in " + str(original))
        games.append(result)
    finished = [g for g in games if g["outcome"] is not None]
    outcomes = Counter(g["outcome"] for g in finished)
    summary.update(passed=True, completed=len(finished), unfinished=len(games) - len(finished), outcomes=outcomes,
                   ratesAmongCompleted={k: v / len(finished) for k, v in outcomes.items()},
                   meanCompletedTicks=statistics.mean(g["ticks"] for g in finished) if finished else None)
    dump(args.output / "summary.json", summary)
    print(json.dumps({k: v for k, v in summary.items() if k != "games"}))


def tune(args, runner):
    """Branch after the specified advance. Replay an identical suffix for each value."""
    def unique(pairs):
        data = dict(pairs)
        require(len(data) == len(pairs), "DuplicateCommandProperty")
        return data

    def integer(text):
        require(text != "-0", "InvalidInteger")
        return int(text)

    commands = json.loads(args.commands.read_bytes().decode("utf-8"), object_pairs_hook=unique, parse_int=integer)
    require(isinstance(commands, dict) and set(commands) == {"formatVersion", "operations"} and
            type(commands["formatVersion"]) is int and commands["formatVersion"] == 2 and
            isinstance(commands["operations"], list), "ExpectedV2Commands")
    operations = commands["operations"]
    ticks = [0]
    for index, operation in enumerate(operations):
        if operation == {"op": "advance"}:
            ticks.append(index + 1)
        else:
            require(isinstance(operation, dict) and set(operation) == {"op", "command"} and
                    operation["op"] == "submit", "InvalidOperation")
    require(0 <= args.at < len(ticks) - 1 and ticks[-1] == len(operations), "ExpectedNonemptyCompleteSuffix")
    boundary = ticks[args.at]
    results = []
    with session(runner, args.scenario, args.seed, {}) as ask:
        for operation in operations[:boundary]:
            ask(**operation)
        snapshot = ask("checkpoint")["snapshot"]
        for value in args.values:
            if results:
                ask("revert", tick=str(len(ticks) - 1), configHash=results[-1]["configHash"])
            start = ask("tune", tick=snapshot["runtime"]["tick"], configHash=snapshot["configHash"],
                        field=args.field, value=value)
            for operation in operations[boundary:]:
                ask(**operation)
            results.append(dict(value=value, configHash=start["configHash"], observation=ask("observe")))
        record = ask("trials")
        ask("verifyTrials", record=record)
    args.output.mkdir(parents=True, exist_ok=False)
    summary = dict(tick=args.at, field=args.field, results=results)
    dump(args.output / "trials.json", record)
    dump(args.output / "summary.json", summary)
    print(json.dumps(summary))


def register(commands, default_scene):
    trials = commands.add_parser("tune", help="compare trial values from a shared checkpoint")
    trials.add_argument("--scenario", type=Path, default=default_scene)
    trials.add_argument("--seed", type=int, default=42)
    trials.add_argument("--commands", type=Path, required=True)
    trials.add_argument("--at", type=int, required=True, help="number of advances before the checkpoint")
    trials.add_argument("--field", required=True)
    trials.add_argument("--values", type=int, nargs="+", required=True)
    trials.add_argument("--output", type=Path, required=True)

    for action in ("session", "fuzz", "balance", "reproduce", "shrink"):
        parser = commands.add_parser(action, help={
            "session": "control the game over stdin JSON lines", "fuzz": "verify legal play and restore continuity",
            "balance": "summarize seeded bot matches", "reproduce": "check a retained failure",
            "shrink": "remove ticks while preserving the failure"
        }[action])
        if action in ("reproduce", "shrink"):
            parser.add_argument("bundle", type=Path)
        elif action == "session":
            source = parser.add_mutually_exclusive_group()
            source.add_argument("--scenario", type=Path, default=default_scene)
            source.add_argument("--snapshot", type=Path)
            parser.add_argument("--seed", type=int)
        else:
            parser.add_argument("--scenario", type=Path, default=default_scene)
            parser.add_argument("--seed", type=int, default=0)
        if action in ("fuzz", "balance"):
            parser.add_argument("--seeds", type=int, default=10)
            parser.add_argument("--ticks", type=int, default=100)
            parser.add_argument("--policy", choices=("random", "greedy"), default="random")
            parser.add_argument("--invariant", type=json.loads)
        if action not in ("session", "reproduce"):
            parser.add_argument("--output", required=True, type=Path)
            parser.add_argument("--budget", type=int, default=32, help="maximum reduction attempts (0 disables automatic reduction)")


def execute(args, runner):
    if not runner.is_file():
        raise ValueError("Build the game Runner first")
    if not 0 <= getattr(args, "budget", 0) <= 1000:
        raise ValueError("Reduction budget must be between 0 and 1000")
    if args.action == "tune":
        return tune(args, runner)
    if args.action == "session":
        if args.snapshot and args.seed is not None:
            raise ValueError("A snapshot supplies its own random state")
        source = ["--snapshot", args.snapshot] if args.snapshot else ["--scenario", args.scenario, "--seed", str(args.seed or 0)]
        raise SystemExit(subprocess.call(["dotnet", runner, "session", *source]))
    if args.action in ("fuzz", "balance"):
        batch(args, runner)
    else:
        replay_failure(args, runner)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    register(parser.add_subparsers(dest="action", required=True), ROOT / "examples/data/grid.scenario.json")
    try:
        execute(parser.parse_args(), EXAMPLES)
    except (Finding, ValueError, OSError, KeyError, IndexError, TypeError, subprocess.SubprocessError) as error:
        parser.exit(1, f"{error}\n")
