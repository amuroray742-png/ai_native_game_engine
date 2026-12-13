"""Create a game-owned ruleset and its first playable fixture from the pinned template."""
import json
import shutil

PRESETS = ("basic", "turn-based", "realtime", "realtime-physics")
GAMES = {"turn-based": ("last-stone", 9), "realtime": ("relay-run", 5), "realtime-physics": ("puck-rush", 3)}


def commands(preset, goal):
    ops = []

    def step(right, seat, count):
        ops.append({"op": "submit", "command": {"type": "Right" if right else "Left", "seat": seat}})
        ops.extend({"op": "advance"} for _ in range(count))

    if preset == "turn-based":
        for i in range((goal + 1) // 2):
            step(i * 2 + 1 < goal, i % 2, 1)
    elif preset == "realtime":
        for i in range(goal):
            step(i % 2 == 0, i % 2, 10)
    else:
        step(True, 0, 6)
        step(True, 1, 36)
    return {"formatVersion": 2, "operations": ops}


def configure_challenge(project, preset):
    if preset == "basic":
        return
    game_id, goal = GAMES[preset]
    assets = project / "Unity/Assets"
    source = project / "Framework/templates/challenge"
    for original, name, target in (
            ("Game/ScoreScreen", "ChallengeScreen", "ChallengeScreen"),
            ("Game/Rules/ScoreRules", preset, "Round"),
            ("Game/Rules/ScoreModule", "ChallengeModule", "ChallengeModule"),
            ("Tests/ScorePlayTests", "ChallengePlayTests", "ChallengePlayTests")):
        old = assets / (original + ".cs")
        new = old.with_name(target + ".cs")
        old.rename(new)
        old.with_suffix(".cs.meta").rename(new.with_suffix(".cs.meta"))
        shutil.copyfile(source / (name + ".cs"), new)
    scene = {"formatVersion": 2, "gameId": game_id, "gameVersion": 1, "configuration": {"goal": goal}}
    for path, data in ((assets / "StreamingAssets/game.scenario.json", scene),
                       (project / "click.commands.json", commands(preset, goal))):
        path.write_text(json.dumps(data, indent=2) + "\n", encoding="utf-8")
    entry = project / "Runner/Program.cs"
    entry.write_bytes(adapt_entry(entry))
    shutil.copyfile(source / "README.md", project / "README.md")


def adapt_entry(entry):
    return entry.read_bytes().replace(b"using ClickGame;", b"using Challenge;").replace(b"new ScoreModule()", b"new ChallengeModule()")
