"""Measure direct Jolt and rendered sphere contact on two graphical Windows arena clients."""
import argparse
import csv
import json
import math
from pathlib import Path

def read_rows(report, seat, up, down):
    with (report / f"timing-{seat}.csv").open(encoding="utf-8-sig", newline="") as stream:
        rows = [{k: float(v) for k, v in r.items()} for r in csv.DictReader(stream)]
    if not rows or any(not all(map(math.isfinite, row.values())) for row in rows):
        raise ValueError("Missing or non-finite render samples")
    if any(b["frame"] != a["frame"] + 1 for a, b in zip(rows, rows[1:])):
        raise ValueError("Nonconsecutive render frames")
    if any(b["time"] <= a["time"] for a, b in zip(rows, rows[1:]) if a["authorityTick"] >= 24):
        raise ValueError("Non-increasing render times during the measurement")
    if any((row["uplinkMs"], row["downlinkMs"]) != (up, down) for row in rows):
        raise ValueError("Unexpected client latency settings")
    if down and max(row["downlinkWaitMs"] for row in rows) < down:
        raise ValueError("Downlink delay was not exercised")
    return rows


def server_clearance(path, end_tick):
    """Final server positions at each step, including any later input revisions."""
    poses = {}
    contact_starts = {}
    rooms = set()
    with path.open(encoding="utf-8-sig", newline="") as stream:
        for row in csv.DictReader(stream):
            rooms.add(row["room"])
            pos = tuple(float(row[axis]) for axis in ("x", "y", "z"))
            if not all(map(math.isfinite, pos)):
                raise ValueError("Non-finite authoritative position")
            tick, seat = int(row["tick"]), int(row["seat"])
            poses[tick, seat] = pos
            if seat in (0, 1) and "contactStartedWithSeats" in row:
                contact_starts[tick, seat] = bool(int(row["contactStartedWithSeats"]) & (1 << (1 - seat)))
    if len(rooms) != 1:
        raise ValueError("Expected authoritative positions from one room")
    # 两颗玩家球各自半径为 0.55 米（ArenaRules.PlayerRadius）。每一步均取最后一次修订。
    gaps = [math.dist(poses[tick, 0], poses[tick, 1]) - 1.1 for tick in range(24, end_tick + 1)]
    closest = min(gaps)
    result = {"fromTick": 24, "toTick": end_tick, "closestTick": 24 + gaps.index(closest),
              "minSurfaceGapCm": closest * 100, "maxOverlapCm": max(0, -closest) * 100}
    if contact_starts:
        ticks = range(24, end_tick + 1)
        if any(contact_starts[t, 0] != contact_starts[t, 1] for t in ticks):
            raise ValueError("Inconsistent authoritative A-B contact event")
        result["directContactStartTicks"] = [t for t in ticks if contact_starts[t, 0]]
    return result


def encounter(rows):
    hits = [r for r in rows if r["physical"]]
    if not hits:
        raise ValueError("Missing a direct A-B physics contact")
    hit = hits[0]
    # A later impact must not supply a missing visual onset for the first one.
    # Extrema below still describe the entire prescribed push or chase.
    first_encounter = rows
    apart = None
    for i, row in enumerate(rows):
        if row["frame"] > hit["frame"] and not row["physical"] and row["predGapM"] > .05:
            if apart is None:
                apart = i
            if row["predTick"] - rows[apart]["predTick"] >= 2:
                first_encounter = rows[:apart]
                break
        else:
            apart = None
    shown = next((r for r in first_encounter if r["shownGapM"] <= 0), None)
    close = next((r for r in first_encounter if r["shownGapM"] <= .01), None)
    impact_times = [hit["time"]] + ([shown["time"]] if shown else [])
    near = [(a, b) for a, b in zip(rows, rows[1:])
            if any(a["time"] <= t + .1 and b["time"] >= t - .1 for t in impact_times)]
    max_interval = max((b["time"] - a["time"] for a, b in near), default=0)
    return {
        "physicsFrame": int(hit["frame"]), "physicsTickAtRender": int(hit["predTick"]),
        "visualFrame": int(shown["frame"]) if shown else None,
        "visualMinusPhysicsFrames": int(shown["frame"] - hit["frame"]) if shown else None,
        "withinOneCmMinusPhysicsFrames": int(close["frame"] - hit["frame"]) if close else None,
        "minimumShownGapCm": 100 * min(r["shownGapM"] for r in rows),
        "minimumShownGapDuringFirstEncounterCm": 100 * min(r["shownGapM"] for r in first_encounter),
        "maxRenderIntervalNearImpactMs": 1000 * max_interval,
        "framesAheadOfNetworkBeforeImpact": sum(r["frame"] < hit["frame"] and r["shownTick"] > r["netTick"] + .25
                                               for r in rows),
        "maxGapDuringPhysicsCm": 100 * max(0, max(r["shownGapM"] for r in hits)),
        "maxVisualOverlapCm": 100 * max(0, -min(r["shownGapM"] for r in rows)),
        "maxPredictedOverlapCm": 100 * max(0, -min(r["predGapM"] for r in rows)),
        "maxSurfaceDistanceErrorDuringContactCm": 100 * max(abs(r["shownGapM"] - r["predGapM"]) for r in hits),
        "authorityAX": hit["authAX"], "authorityBX": hit["authBX"],
    }


def rechase(rows, seat):
    first = next((i for i, r in enumerate(rows) if r["physical"]), None)
    if first is None:
        raise ValueError("Missing the initial A-B contact")
    released = next((i for i in range(first + 1, len(rows)) if not rows[i]["following"]), None)
    if released is None:
        raise ValueError("Playback did not release the other player after the first contact")
    entry = next((i for i in range(released + 1, len(rows)) if rows[i]["following"]), None)
    if entry is None:
        raise ValueError("Playback did not re-enter prediction")
    apart = rows[released:entry]
    if not apart or max(r["predGapM"] for r in apart) < .5 or not any(r["stickA"] < 0 for r in rows[:entry]):
        raise ValueError("A did not retreat and separate before pursuing B")
    second = next((i for i in range(entry, len(rows)) if rows[i]["physical"]), None)
    if second is None:
        raise ValueError("Missing physical contact during the second chase")
    if rows[-1]["predTick"] - rows[second]["predTick"] < 40:
        raise ValueError("The trace ended before the post-impact playback could be measured")
    before_contact = rows[entry - 1:second]
    if len(before_contact) < 5 or any(not 1.8 <= r["authBvx"] <= 2.2 for r in before_contact):
        raise ValueError("B did not maintain 2 m/s before the second contact")
    if not any(r["authAvx"] > r["authBvx"] and r["authAX"] < r["authBX"] for r in before_contact):
        raise ValueError("A did not catch B from behind")
    # 分隔点取退开时的最大间隙，允许画面第二次碰撞比物理早或晚。
    pivot = max(range(released, entry), key=lambda i: rows[i]["predGapM"])
    impact = encounter(rows[pivot:])
    if impact["maxRenderIntervalNearImpactMs"] > 60:
        raise ValueError("Render stalled near the second impact")
    def rate(a, b, field):
        return (b[field] - a[field]) / (b["time"] - a["time"])

    # 上限的单位是物理步 / 实时秒；接触后尚未追完的画面也必须计入。
    end = next((i for i in range(second + 1, len(rows)) if not rows[i]["following"]), len(rows))
    follow = rows[entry - 1:end]
    ratios = [rate(a, b, "shownTick") / 60 for a, b in zip(follow, follow[1:])]
    result = {"firstPhysicsFrame": int(rows[first]["frame"]), "reentryFrame": int(rows[entry]["frame"]),
              "peakPlaybackRate": max(ratios), "minPlaybackRate": min(ratios),
              "leadAtReentrySteps": rows[entry]["predTick"] - rows[entry - 1]["shownTick"], "secondContact": impact}
    if seat == 0:
        speeds = [rate(a, b, "shownBX") for a, b in zip(before_contact, before_contact[1:])]
        result.update(peakShownSpeedMps=max(speeds), meanShownSpeedMps=rate(before_contact[0], before_contact[-1], "shownBX"),
                      minServerSpeedMps=min(r["authBvx"] for r in before_contact),
                      maxServerSpeedMps=max(r["authBvx"] for r in before_contact))
    return result


def approach_window(rows, scenario, seat):
    entry = next((i for i in range(1, len(rows)) if rows[i]["following"] and not rows[i - 1]["following"]), None)
    if entry is None:
        raise ValueError("Missing transition from network playback to predicted approach")
    event = next((i for i, r in enumerate(rows) if r["physical"]), None)
    if scenario == "head-on":
        if event is None or event <= entry:
            raise ValueError("The two balls must enter prediction before colliding")
        lead = rows[max(0, event - 8):event]
        if not any(r["authAvx"] > 5 and r["authBvx"] < -5 for r in lead):
            raise ValueError("Missing a high-speed head-on approach")
        end = event
    else:
        if event is not None or min(r["predGapM"] for r in rows) <= 0:
            raise ValueError("The swerve did not avoid the physical collision")
        acknowledged = next((i for i, r in enumerate(rows) if r["stickAZ"] > 50), None)
        # A 的驱动在这一张画面按下侧向摇杆；B 只能通过权威快照得知 A 的输入。
        turn = (next((i for i, r in enumerate(rows) if r["predAX"] >= -3.65), None)
                if seat == 0 else acknowledged)
        release = next((i for i in range(entry + 1, len(rows)) if not rows[i]["following"]), None)
        event = min(range(len(rows)), key=lambda i: rows[i]["predGapM"])
        if (acknowledged is None or acknowledged >= event or turn is None or release is None
                or not entry < turn < event or release < turn):
            raise ValueError("Missing a turn after prediction entry and before closest approach")
        if not (rows[entry]["authAX"] < rows[entry]["authBX"] and rows[-1]["authAX"] > rows[-1]["authBX"]
                and rows[-1]["authAZ"] - rows[entry]["authAZ"] > 1):
            raise ValueError("The authority did not confirm A passed B to the side")
        end = next((i for i in range(release + 1, len(rows)) if
                    not rows[i]["following"] and abs(rows[i]["shownTick"] - rows[i]["netTick"]) < 1e-6), None)
        if end is None or any(r["following"] for r in rows[release:]):
            raise ValueError("The other ball did not settle back on the network timeline")
    # 帧号按每端自己的渲染计数。选中的首张画面同前一帧配对，以捕获切换边缘。
    window = rows[entry - 1:end + 1]
    intervals = [(a, b, b["time"] - a["time"]) for a, b in zip(window, window[1:])]
    ratios = [(b["shownTick"] - a["shownTick"]) / (60 * dt) for a, b, dt in intervals]
    result = {"entryFrame": int(rows[entry]["frame"]), "entryPredTick": int(rows[entry]["predTick"]),
              "entryLagSteps": rows[entry]["predTick"] - rows[entry]["shownTick"],
              "entryToEventMs": 1000 * (rows[event]["time"] - rows[entry]["time"]),
              "lagAtEventSteps": rows[event]["predTick"] - rows[event]["shownTick"],
              "maxPlaybackSpeed": max(ratios), "minPlaybackSpeed": min(ratios),
              "maxRenderIntervalDuringApproachMs": 1000 * max(dt for _, _, dt in intervals)}
    if scenario == "swerve":
        near = [r for r in rows if abs(r["time"] - rows[event]["time"]) <= .1]
        result.update(turnFrame=int(rows[turn]["frame"]), releaseFrame=int(rows[release]["frame"]),
                      rejoinedFrame=int(rows[end]["frame"]), minPhysicalClearanceCm=100 * rows[event]["predGapM"],
                      minVisualClearanceCm=100 * min(r["shownGapM"] for r in rows),
                      maxGapNearPassCm=100 * max(r["shownGapM"] for r in near),
                      maxOverlapCm=100 * max(0, -min(r["shownGapM"] for r in rows)),
                      visualContact=any(r["shownGapM"] <= 0 for r in rows))
        if seat == 0:
            if any(r["authBvx"] >= 0 for r in rows[entry:end + 1]):
                raise ValueError("B reversed physically during the swerve")
            speeds = [(a["shownBX"] - b["shownBX"]) / dt for a, b, dt in intervals]
            release_at = release - entry
            turn_at = turn - entry
            retreat = [max(0, b["shownBX"] - a["shownBX"]) * 1000 for a, b, _ in intervals]
            result.update(peakShownSpeedMps=max(speeds), releaseSpeedsMps=speeds[release_at - 1:release_at + 2],
                          maxSpeedRiseAfterTurnMps=max(0, max(y - x for x, y in zip(speeds[turn_at - 1:], speeds[turn_at:]))),
                          maxSpeedRiseOnReturnMps=max(0, max(y - x for x, y in zip(speeds[release_at - 1:], speeds[release_at:]))),
                          maxBackwardsMm=max(retreat), totalBackwardsMm=sum(retreat))
    return result


def measure(report, scenario, up, down, *, reject_stalls=True):
    clients = [read_rows(report, seat, up, down) for seat in range(2)]
    coordinates = ("authAX", "authBX", "authAZ", "authBZ") if scenario == "swerve" else ("authAX", "authBX")
    authority = [{r["authorityTick"]: tuple(r[key] for key in coordinates) for r in rows} for rows in clients]
    common = authority[0].keys() & authority[1].keys()
    if len(common) < 20 or any(authority[0][t] != authority[1][t] for t in common):
        raise ValueError("The two clients did not observe the same authority")
    if scenario == "rechase":
        return {"scenario": scenario, "uplinkMs": up, "downlinkMs": down, "commonSnapshots": len(common),
                "seats": [rechase(rows, seat) for seat, rows in enumerate(clients)]}
    if scenario == "swerve":
        seats = [approach_window([r for r in rows if r["authorityTick"] >= 24], scenario, seat)
                 for seat, rows in enumerate(clients)]
        if reject_stalls and any(seat["maxRenderIntervalDuringApproachMs"] > 60 for seat in seats):
            raise ValueError("Render stalled during approach or handoff")
        return {"scenario": scenario, "uplinkMs": up, "downlinkMs": down, "commonSnapshots": len(common), "seats": seats}
    results = []
    for rows in clients:
        rows = [r for r in rows if r["authorityTick"] >= 24]
        if scenario == "wall":
            # The joystick reverses, then drives forward again. Split at the widest
            # separation during the retreat so a single sustained contact cannot pass twice.
            pivot = max((i for i, r in enumerate(rows) if 208 <= r["authorityTick"] <= 280),
                        key=lambda i: rows[i]["predGapM"])
            if (rows[pivot]["physical"] or rows[pivot]["predGapM"] < .2 or rows[pivot]["shownGapM"] <= 0
                    or not any(r["stickA"] < 0 for r in rows[:pivot])):
                raise ValueError("The wall scenario did not retreat between pushes")
            attempts = [encounter(rows[:pivot]), encounter(rows[pivot:])]
            if any(a["authorityBX"] < 10.5 for a in attempts):
                raise ValueError("B was not at the wall for both encounters")
        else:
            attempts = [encounter(rows)]
            first = next(i for i, r in enumerate(rows) if r["physical"])
            lead_in = rows[max(0, first - 10):first]
            if scenario == "head-on":
                valid = any(r["authAvx"] > 1 and r["authBvx"] < -1 for r in lead_in)
            else:
                valid = any(r["authAX"] < r["authBX"] and r["authAvx"] > r["authBvx"] > .2 for r in lead_in)
            if not valid:
                raise ValueError("The authoritative approach did not match the requested scenario")
        if reject_stalls and any(each["maxRenderIntervalNearImpactMs"] > 60 for each in attempts):
            raise ValueError("Render stalled for over 60 ms near a measured impact")
        result = {"renderFrames": len(rows), "encounters": attempts}
        if scenario == "head-on" and "predAvx" in rows[0]:
            result.update(approach_window(rows, scenario, len(results)))
            if reject_stalls and result["maxRenderIntervalDuringApproachMs"] > 60:
                raise ValueError("Render stalled during approach or handoff")
        results.append(result)
    return {"scenario": scenario, "uplinkMs": up, "downlinkMs": down, "commonSnapshots": len(common), "seats": results}


if __name__ == "__main__":
    from verify_arena_contact import play

    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("report", type=Path)
    parser.add_argument("--player", type=Path)
    parser.add_argument("--scenario", choices=("head-on", "chase", "wall", "rechase", "swerve"), required=True)
    parser.add_argument("--port", type=int, default=19082)
    parser.add_argument("--uplink-ms", type=int, default=0)
    parser.add_argument("--downlink-ms", type=int, default=0)
    parser.add_argument("--max-playback-rate", type=float, help="check both clients' measured playback against this limit")
    args = parser.parse_args()
    if args.max_playback_rate is not None and (args.scenario not in ("head-on", "rechase", "swerve") or
            not math.isfinite(args.max_playback_rate) or args.max_playback_rate <= 0):
        parser.error("--max-playback-rate requires head-on, rechase or swerve and a finite positive limit")
    report = args.report.resolve()
    if args.player:
        play(args.player.resolve(), args.port, args.scenario, report, args.uplink_ms, args.downlink_ms)
    result = measure(report, args.scenario, args.uplink_ms, args.downlink_ms)
    authority_file = report / "authority-poses.csv"
    if args.scenario in ("head-on", "swerve") and authority_file.is_file():
        result["authority"] = server_clearance(authority_file, 127 if args.scenario == "head-on" else 178)
        starts = result["authority"].get("directContactStartTicks")
        if starts is not None and bool(starts) != (args.scenario == "head-on"):
            raise SystemExit("Unexpected authoritative A-B contact event history")
    print(json.dumps(result, indent=2))
    if args.max_playback_rate is not None:
        for seat in result["seats"]:
            if args.scenario == "rechase":
                low, high = seat["minPlaybackRate"], seat["peakPlaybackRate"]
            elif "minPlaybackSpeed" not in seat:
                parser.error("The recorded head-on trace predates playback speed measurements")
            else:
                low, high = seat["minPlaybackSpeed"], seat["maxPlaybackSpeed"]
            if low < -1e-6 or high > args.max_playback_rate + 1e-6:
                raise SystemExit("Remote player playback reversed or exceeded the requested speed limit")
