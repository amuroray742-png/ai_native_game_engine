"""Example-specific bot decisions and observation checks. Game rules remain in the Runner."""
import json


class Finding(Exception):
    """Stable identity used for reproduction and reduction."""


def require(condition, signature):
    if not condition:
        raise Finding(signature)


def check_observation(game, config, observation, invariant):
    if game == "grid-game":
        units = observation["units"]
        require(len({u["id"] for u in units}) == len(units), "DuplicateUnit")
        occupied = {(p["x"], p["y"]) for p in config["obstacles"]}
        for unit in units:
            cell = unit["x"], unit["y"]
            require(cell not in occupied, "CellOccupied")
            occupied.add(cell)
            require(0 <= cell[0] < config["width"] and 0 <= cell[1] < config["height"], "OutsideBoard")
            require(unit["health"] >= 0, "NegativeHealth")
        defeated = [u for u in units if u["health"] == 0]
        winner = observation["winner"]
        require((not defeated and winner is None) or
                (len(defeated) == 1 and winner == observation["activeSide"] and defeated[0]["side"] != winner),
                "InvalidWinner")
        require(0 <= observation["actionPoints"] <= config["actionPointsPerTurn"], "ActionBudget")
    elif game == "physics-sandbox":
        players = observation["players"]
        require(sorted(p["seat"] for p in players) == sorted(config["seats"]), "SeatMismatch")
        require(all(p["lives"] >= 0 for p in players), "NegativeLives")
        ids = [body["id"] for body in observation["bodies"]]
        require(len(set(ids)) == len(ids), "DuplicateBody")
        require(all(p["lives"] == 0 or p["bodyId"] in ids for p in players), "MissingPlayerBody")
    elif game == "click-game":
        require(observation >= 0, "NegativeScore")
    elif game in ("last-stone", "relay-run", "puck-rush"):
        require(observation["remaining"] >= 0, "NegativeRemaining")
        if game != "puck-rush":
            require(0 <= observation["position"] <= observation["goal"], "ProgressBounds")
    if invariant is not None:
        value = observation
        for key in invariant["path"]:
            value = value[key]
        if isinstance(value, str) and value.isdigit():
            value = int(value)
        if type(value) not in (int, float):
            raise ValueError("The invariant must select a number")
        for bound in ("min", "max"):
            if bound in invariant:
                within = value >= invariant[bound] if bound == "min" else value <= invariant[bound]
                require(within, "Observation/" + json.dumps(invariant["path"]) + "/" + bound)


def choose(rng, policy, game, view, commands):
    if game == "physics-sandbox":
        # Each live player submits exactly one control for this physics step.
        positions = {body["id"]: body["position"] for body in view["bodies"]}
        picked = []
        for player in view["players"]:
            choices = [c for c in commands if c["seat"] == player["seat"]]
            if not choices:
                continue
            if policy == "greedy":
                x, _, z = positions[player["bodyId"]]
                # Favor movement toward the center. Ties are seeded.
                rng.shuffle(choices)
                picked.append(min(choices, key=lambda c: x * c["stickX"] + z * c["stickZ"]))
            else:
                picked.append(rng.choice(choices))
        return picked
    if policy == "greedy":
        if game == "grid-game":
            attacks = [c for c in commands if c["type"] == "Attack"]
            moves = [c for c in commands if c["type"] == "Move"]
            if attacks:
                return [rng.choice(attacks)]
            if moves:
                units = {u["id"]: u for u in view["units"]}

                def distance(command):
                    unit = units[command["unitId"]]
                    dx, dy = {"Up": (0, 1), "Down": (0, -1), "Left": (-1, 0), "Right": (1, 0)}[command["direction"]]
                    return min(abs(unit["x"] + dx - enemy["x"]) + abs(unit["y"] + dy - enemy["y"])
                               for enemy in units.values() if enemy["side"] != unit["side"])

                rng.shuffle(moves)
                return [min(moves, key=distance)]
        if game in ("last-stone", "relay-run", "puck-rush"):
            right = game == "puck-rush" or (game == "relay-run" and view["turn"] == 0) or (
                game == "last-stone" and view["remaining"] % 3 == 2)
            preferred = "Right" if right else "Left"
            return [rng.choice([c for c in commands if c["type"] == preferred])]
    return [rng.choice(commands)]


def outcome(game, view):
    if game == "grid-game":
        return view["winner"]
    if game == "physics-sandbox" and view["outcomeTick"] is not None:
        return "draw" if view["winnerSeat"] < 0 else str(view["winnerSeat"])
    if game in ("last-stone", "relay-run", "puck-rush"):
        return view["result"] or None
    return None
