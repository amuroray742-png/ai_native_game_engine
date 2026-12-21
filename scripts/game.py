"""Create a standalone Unity game, add optional dependencies, or restore them."""
import argparse
import agent_play
from game_template import PRESETS
import game_tools
from pathlib import Path
import subprocess
import sys
import xml.etree.ElementTree as ET

from game_features import (FEATURES, install_features, merge_unity_packages, read_json,
                           update_play_assembly)
from game_files import Changes, exclusive
from new_game import ROOT, create, git
from prepare_game import record_installation, stage_dependencies


def installed_features(root, *, upgrading=False):
    # Earlier pins have no upgrade command. A newer checkout may bootstrap that one operation.
    if not upgrading and (root / "Framework").resolve() != ROOT:
        raise ValueError("Run the command from the game root using its own Framework/scripts/game.py.")
    if (root / "Framework").resolve() != root / "Framework" or not (root / "Runner/Runner.csproj").is_file():
        raise ValueError("Run the command from the game root using its own Framework/scripts/game.py.")
    if not git(root, "ls-files", "--stage", "--", "Framework").startswith("160000 "):
        raise ValueError("Expected Framework to be the game's pinned Git submodule.")
    if not (root / "game.json").exists():  # Games created by the original starter.
        return set()
    state = read_json(root, "game.json")
    if not isinstance(state, dict) or type(state.get("formatVersion")) is not int or state["formatVersion"] != 1:
        raise ValueError("Unsupported scaffold format in game.json. Expected formatVersion 1.")
    if state.get("template", "basic") not in PRESETS:
        raise ValueError("Unknown game.json template")
    features = state.get("features")
    if not isinstance(features, list) or any(item not in FEATURES for item in features):
        raise ValueError(f"Invalid game.json features: {features}")
    return set(features)


def configure(root, requested):
    installed_features(root)  # Verify ownership before creating anything under this directory.
    with exclusive(root / "artifacts/scaffold.lock"):
        current = installed_features(root)
        additions = set(requested or ()) - current
        if requested is not None and not additions:
            print("Selected features are already installed.")
            return
        changes = Changes(root)
        if additions:
            if additions.intersection({"multiplayer", "save"}):
                from game_features import stage_entry
                stage_entry(changes)
            install_features(changes, additions)
        features = current | additions
        merge_unity_packages(changes, multiplayer="multiplayer" in features, save="save" in features)
        update_play_assembly(changes, additions)
        if "localization" in features:
            from game_localization import stage_localization
            stage_localization(changes, "localization" in additions)
        stage_dependencies(changes, features, additions)
        if additions or not (root / "game.json").exists():
            state = read_json(root, "game.json") if (root / "game.json").exists() else {"formatVersion": 1}
            state["features"] = sorted(features)
            changes.json("game.json", state)
        def finish_installation():
            if (root / "Config/schema.json").exists():
                import game_config
                game_config.main(root, ["build"], after_build=lambda: record_installation(root, features))
            else:
                record_installation(root, features)
        changes.apply(after_write=finish_installation)
    print(f"Dependencies ready (features: {', '.join(sorted(features)) or 'none'})")
    for name in sorted(additions):
        print(f"Integration guide: docs/{name}.md")


def choose(prompt, answers, default):
    while True:
        value = input(prompt).strip().lower() or default
        if value in answers:
            return answers[value]
        print("Choose one of: " + ", ".join(answers))


def main():
    if sys.argv[1:2] == ["config"]:
        import game_config
        game_config.main(Path.cwd().resolve(), sys.argv[2:])
        return
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="action", required=True)
    new = commands.add_parser("create", help="create a game outside the framework checkout")
    new.add_argument("directory", type=Path)
    new.add_argument("--framework-url")
    new.add_argument("--template", choices=PRESETS, default="basic")
    new.add_argument("--mode", choices=("singleplayer", "multiplayer"))
    new.add_argument("--save", action="store_true")
    new.add_argument("--localization", action="store_true")
    new.add_argument("--physics", action=argparse.BooleanOptionalAction, default=None)
    new.add_argument("--non-interactive", action="store_true")
    add = commands.add_parser("add", help="install optional game features")
    add.add_argument("features", nargs="*", metavar="FEATURE")
    add.add_argument("--non-interactive", action="store_true")
    commands.add_parser("prepare", help="restore installed dependencies after a clone or upgrade")
    server = commands.add_parser("server", help="start or stop this game's local multiplayer server")
    actions = server.add_subparsers(dest="server_action", required=True)
    start = actions.add_parser("start")
    start.add_argument("--run-id")
    start.add_argument("--dynamic-ports", action="store_true")
    stop = actions.add_parser("stop")
    stop.add_argument("manifest", type=Path)
    game_tools.register(commands)
    agent_play.register(commands, Path(game_tools.SCENE))
    args = parser.parse_args()
    root = Path.cwd().resolve()
    try:
        if args.action in ("session", "tune", "balance", "fuzz", "reproduce", "shrink"):
            installed_features(root)
            game_tools.compile_game(root, set())
            agent_play.execute(args, root / game_tools.RUNNER)
            return
        if args.action not in ("server", "prepare", "add", "create"):
            game_tools.run_tool(root, installed_features(root, upgrading=args.action == "upgrade"), args)
            return
        if args.action == "server":
            if "multiplayer" not in installed_features(root):
                raise ValueError("Install multiplayer first using game.py add multiplayer.")
            command = [sys.executable, str(ROOT / "scripts/server" / (args.server_action + "_local.py")),
                       "--project", str(root)]
            if args.server_action == "stop":
                command.append(str(args.manifest))
            else:
                if args.run_id:
                    command += ["--run-id", args.run_id]
                if args.dynamic_ports:
                    command.append("--dynamic-ports")
            subprocess.run(command, check=True)
            return
        if args.action == "prepare":
            configure(root, None)
            return
        interactive = sys.stdin.isatty() and not args.non_interactive
        yes_no = {"y": True, "yes": True, "n": False, "no": False}
        if args.action == "create":
            mode = args.mode
            if interactive and mode is None:
                mode = choose("Game mode [1 singleplayer / 2 multiplayer] (1): ",
                              {"1": "singleplayer", "2": "multiplayer"}, "1")
            physics = args.physics
            if args.template == "realtime-physics":
                if physics is False:
                    raise ValueError("The realtime-physics template requires Jolt")
                physics = True
            if interactive and physics is None:
                physics = choose("Add Jolt physics? [y/N] ", yes_no, "n")
            features = (["multiplayer"] if mode == "multiplayer" else []) + (["physics"] if physics else [])
            if args.localization:
                features.append("localization")
            if args.save:
                features.append("save")
            game = create(args.directory, args.framework_url, features, args.template)
            print(f"Open {game / 'Unity'} and play Assets/Scenes/Main.unity.")
            return
        selected = args.features
        if any(item not in FEATURES for item in selected) or (not selected and not interactive):
            add.error("specify one or more features: multiplayer, physics, localization, save")
        if not selected:
            remaining = sorted(set(FEATURES) - installed_features(root))
            selected = [name for name in remaining if choose(f"Add {name}? [y/N] ", yes_no, "n")]
            if not selected:
                print("No features selected.")
                return
        configure(root, selected)
    except (OSError, ValueError, RuntimeError, KeyError, IndexError, TypeError, ET.ParseError, subprocess.SubprocessError, agent_play.Finding) as error:
        parser.exit(1, f"Could not {args.action} game: {error}\n")


if __name__ == "__main__":
    main()
