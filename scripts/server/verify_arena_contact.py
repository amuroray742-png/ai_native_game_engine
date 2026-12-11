"""Run two graphical Windows clients against a local PhysicsSandbox gateway and check B's rendered trajectory."""
import argparse
import bisect
import csv
import json
import math
import subprocess
import time
from pathlib import Path


def play(player, port, scenario, report, uplink_ms, downlink_ms):
    report.mkdir(parents=True)
    clients = []
    try:
        for seat in range(2):
            args = [str(player), "-force-d3d11", "-screen-fullscreen", "0", "-screen-width", "800",
                    "-screen-height", "600", "-arenaClient", str(seat), "-arenaPort", str(port),
                    "-arenaContact", scenario, "-arenaUplinkMs", str(uplink_ms), "-arenaDownlinkMs", str(downlink_ms),
                    "-sandboxOutput", str(report), "-logFile", str(report / f"{seat}.log")]
            clients.append(subprocess.Popen(args))
        deadline = time.monotonic() + 90
        while any(p.poll() is None for p in clients):
            if time.monotonic() > deadline or any(p.poll() not in (None, 0) for p in clients):
                raise RuntimeError(f"Contact check interrupted. See {report}")
            time.sleep(.2)
        if any(p.returncode for p in clients) or not all((report / f"passed{s}").exists() for s in range(2)):
            raise RuntimeError(f"Contact scenario incomplete. See {report}")
    finally:
        for p in clients:
            if p.poll() is None:
                p.kill()
            p.wait()


def entry_displacement_error(previous, current, ticks, authority):
    """正常播放跨过的轨迹长度属于球的运动；旧版切换还允许首帧停在原处。"""
    moved = current["shownX"] - previous["shownX"]
    if moved == 0:
        return 0

    def position(tick):
        if tick in authority:
            return authority[tick][0]
        right = bisect.bisect_right(ticks, tick)
        if right == 0 or right == len(ticks):
            raise ValueError("Missing authoritative trajectory around the prediction entry")
        a, b = ticks[right - 1:right + 1]
        return authority[a][0] + (authority[b][0] - authority[a][0]) * (tick - a) / (b - a)

    expected = position(current["shownTick"]) - position(previous["shownTick"])
    return abs(moved - expected) * 1000


def direction_errors(moving, authority):
    observed = sorted(authority)
    # 检查两个移动方向，包括实际反弹后的运动。
    # 跳过横跨转向点的区间，因为两端快照无法定位转向发生的时刻。
    backwards, against_reverse, away_while_still = [], [], []
    max_resting_motion = 0
    for previous, current in zip(moving, moving[1:]):
        left = bisect.bisect_right(observed, previous["shownTick"]) - 1
        right = bisect.bisect_left(observed, current["shownTick"])
        if left < 0 or right >= len(observed) or right < left:
            continue
        segment = [authority[t] for t in observed[left:right + 1]]
        delta_mm = (current["shownX"] - previous["shownX"]) * 1000
        dx = [later[0] - earlier[0] for earlier, later in zip(segment, segment[1:])]
        # 贴墙时求解器可能留下极小的带符号残余速度。
        # 球静止时测量它偏离实测静止位置的程度。
        if all(abs(vx) <= .001 for _, vx in segment) and all(abs(d) <= .00001 for d in dx):
            rest_x = segment[-1][0]
            start_error, end_error = previous["shownX"] - rest_x, current["shownX"] - rest_x
            away = abs(end_error) if start_error * end_error < 0 else abs(end_error) - abs(start_error)
            away_while_still.append(max(0, away) * 1000)
            max_resting_motion = max(max_resting_motion, abs(delta_mm))
        elif all(vx >= 0 for _, vx in segment) and all(d >= 0 for d in dx):
            backwards.append(max(0, -delta_mm))
        elif all(vx <= 0 for _, vx in segment) and all(d <= 0 for d in dx):
            against_reverse.append(max(0, delta_mm))
    return {"forwardIntervals": len(backwards), "forwardPullbackMm": sum(backwards),
            "reverseIntervals": len(against_reverse), "reversePullbackMm": sum(against_reverse),
            "stationaryIntervals": len(away_while_still), "awayWhileStillMm": sum(away_while_still),
            "maxRestingMotionMm": max_resting_motion}


def measure(report, scenario, uplink_ms, downlink_ms, require_idle_evidence=False):
    traces = []
    for seat in range(2):
        with (report / f"contact-{seat}.csv").open(encoding="utf-8-sig", newline="") as stream:
            traces.append([{k: float(v) for k, v in row.items()} for row in csv.DictReader(stream)])
    if any(not rows or any(not all(map(math.isfinite, row.values())) for row in rows) for rows in traces):
        raise ValueError("Missing or non-finite render samples")
    idle_columns = {"idleStickX", "idleStickZ"}
    has_idle_sticks = all(idle_columns <= rows[0].keys() for rows in traces)
    if not has_idle_sticks and (require_idle_evidence or any(idle_columns & rows[0].keys() for rows in traces)):
        raise ValueError("Both clients must record B's idle stick in X and Z")
    if any(q["frame"] != p["frame"] + 1 for rows in traces for p, q in zip(rows, rows[1:])):
        raise ValueError("Missing or out-of-order render frames")
    # 初版直连驱动产生的归档没有延迟列。
    if any((row.get("uplinkMs", 0), row.get("downlinkMs", 0)) != (uplink_ms, downlink_ms)
           for rows in traces for row in rows):
        raise ValueError("Recorded client delays differ from requested profile")
    if downlink_ms and any(max(row["downlinkWaitMs"] for row in rows) < downlink_ms for rows in traces):
        raise ValueError("The downlink queues did not exercise the configured delay")
    regressions = {key: sum(q[key] < p[key] - 1e-7 for rows in traces for p, q in zip(rows, rows[1:]))
                   for key in ("netTick", "shownTick")}
    tracks = [{r["authorityTick"]: (r["authorityX"], r["authorityVx"]) for r in rows} for rows in traces]
    common = tracks[0].keys() & tracks[1].keys()
    if len(common) < 20 or any(tracks[0][tick] != tracks[1][tick] for tick in common):
        raise ValueError("Insufficient matching authoritative samples on A and B")
    a = traces[0]
    if has_idle_sticks and any(row["idleStickX"] != 0 or row["idleStickZ"] != 0 for rows in traces for row in rows):
        raise ValueError("B received stick input during the idle scenario")
    hit = next((i for i, r in enumerate(a) if r["contact"]), None)
    if hit is None:
        raise ValueError("A never contacted B")
    if not any(r["stickX"] > 0 for r in a) or any(r["stickX"] < 0 for r in a) != (scenario == "reverse"):
        raise ValueError("Authoritative stick samples do not match the requested scenario")
    # 按 B 的显示时间线比较。实际反向可能发生在两份快照之间，
    # 因此只纳入最后一个已观察到向前移动的步骤及此前的采样。
    observed = sorted(tracks[0])
    end = observed[-1]
    for before, after in zip(observed, observed[1:]):
        x, vx = tracks[0][after]
        if after >= a[hit]["predTick"] and (vx < -.001 or x < tracks[0][before][0] - .00001):
            end = before
            break
    window = []
    for r in a[hit:]:
        if r["shownTick"] > end:
            break
        window.append(r)
    # B 到达墙边后可能再次接触。切换检查覆盖整个碰撞过程。
    # 上面的单向区间只用于位移检查。
    after_hit = a[hit:]
    mode = "following" if "following" in a[0] else "contact"
    releases = sum(p["contact"] > q["contact"] for p, q in zip(after_hit, after_hit[1:]))
    slowing = sum(not r[mode] and r["netTick"] + .01 < r["shownTick"] < r["predTick"] - .01 for r in after_hit)
    recontacts = [abs(q["shownX"] - p["shownX"]) * 1000 for p, q in zip(after_hit, after_hit[1:])
                  if p["contact"] < q["contact"]]
    holds = sum(bool(p[mode] and q[mode]) and p["contact"] < q["contact"] for p, q in zip(after_hit, after_hit[1:]))
    entries = [(p, q) for p, q in zip(a, a[1:]) if p[mode] < q[mode]]
    rejoined = any(not r[mode] and abs(r["netTick"] - r["shownTick"]) < .00001 for r in after_hit)
    if not recontacts and not rejoined:
        raise ValueError("Transition neither rejoined the network timeline nor re-established contact")
    before_rebound = [max(0, previous["shownX"] - current["shownX"]) * 1000 for previous, current in zip(window, window[1:])]
    motion = direction_errors(a[max(0, hit - 1):], tracks[0])
    if not releases or not (slowing or holds) or len(window) < 10 or motion["forwardIntervals"] < 10 or window[-1]["shownX"] <= window[0]["shownX"]:
        raise ValueError("Missing forward motion, contact, or release coverage")
    result = {"frames": len(window), "releases": releases, "slowedFrames": slowing, "commonSnapshots": len(common),
              "firstContactPredictedTick": window[0]["predTick"], "lastForwardAuthorityTick": end,
              "recontacts": len(recontacts), "maxRecontactJumpMm": max(recontacts, default=0), "rejoined": rejoined,
              "heldAcrossRecontacts": holds,
              "maxPredictionEntryJumpMm": max((abs(q["shownX"] - p["shownX"]) * 1000 for p, q in entries), default=0),
              "maxPredictionEntryErrorMm": max((entry_displacement_error(p, q, observed, tracks[0])
                                                for p, q in entries), default=0),
              "maxBackwardsMm": max(before_rebound), "totalBackwardsMm": sum(before_rebound),
              **motion, "tickRegressions": regressions, "renderFrames": [len(rows) for rows in traces],
              "scenario": scenario, "uplinkMs": uplink_ms, "downlinkMs": downlink_ms}
    if has_idle_sticks:
        result["maxRecontactGapMm"] = max((abs(q["predX"] - p["shownX"]) * 1000
            for p, q in zip(after_hit, after_hit[1:]) if p["contact"] < q["contact"]), default=0)
        x0, v0 = tracks[0][observed[-2]]
        x1, v1 = tracks[0][observed[-1]]
        result["endsAtRest"] = max(abs(v0), abs(v1)) <= .001 and abs(x0 - x1) <= .00001
        result["endAuthorityErrorMm"] = abs(a[-1]["shownX"] - a[-1]["authorityX"]) * 1000
    return result


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("report", type=Path)
    parser.add_argument("--player", type=Path, help="omit to analyze an existing pair of traces")
    parser.add_argument("--port", type=int, default=19082)
    parser.add_argument("--scenario", choices=["push", "reverse"], required=True)
    parser.add_argument("--uplink-ms", type=int, default=0, help="added latency on each client")
    parser.add_argument("--downlink-ms", type=int, default=0, help="added latency on each client")
    parser.add_argument("--max-resting-step-mm", type=float,
                        help="fail when a stationary authoritative ball moves farther in one render")
    args = parser.parse_args()
    if args.player and args.max_resting_step_mm is None:
        args.max_resting_step_mm = 10.1
    if args.max_resting_step_mm is not None and (not math.isfinite(args.max_resting_step_mm) or args.max_resting_step_mm < 0):
        parser.error("resting step limit must be finite and nonnegative")
    if args.uplink_ms < 0 or args.downlink_ms < 0:
        parser.error("latency must be nonnegative")
    out = args.report.resolve()
    if args.player:
        play(args.player.resolve(), args.port, args.scenario, out, args.uplink_ms, args.downlink_ms)
    result = measure(out, args.scenario, args.uplink_ms, args.downlink_ms, args.max_resting_step_mm is not None)
    print(json.dumps(result, indent=2))
    if any(result["tickRegressions"].values()):
        raise SystemExit("A playback tick went backwards")
    if result["maxPredictionEntryErrorMm"] > .1:
        raise SystemExit("Prediction entry added displacement beyond the authoritative trajectory")
    direction_error = result["forwardPullbackMm"] + result["reversePullbackMm"] + result["awayWhileStillMm"]
    if max(result["totalBackwardsMm"], direction_error) > .1:
        raise SystemExit("B moved against the authoritative direction")
    if args.max_resting_step_mm is not None and result["maxRestingMotionMm"] > args.max_resting_step_mm:
        raise SystemExit("B jumped in one render after reaching the wall")
    if args.max_resting_step_mm is not None and args.scenario == "push":
        if not result["stationaryIntervals"] or not result["endsAtRest"]:
            raise SystemExit("The sustained push did not exercise a settled wall interval")
        if result["endAuthorityErrorMm"] > .1:
            raise SystemExit("B had not converged to the authoritative wall position at the end")
