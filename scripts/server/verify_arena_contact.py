"""Run two graphical Windows clients against a local PhysicsSandbox gateway and check B's rendered trajectory."""
import argparse
import csv
import json
import subprocess
import time
from pathlib import Path


def play(player, port, scenario, report):
    report.mkdir(parents=True)
    clients = []
    try:
        for seat in range(2):
            args = [str(player), "-force-d3d11", "-screen-fullscreen", "0", "-screen-width", "800",
                    "-screen-height", "600", "-arenaClient", str(seat), "-arenaPort", str(port),
                    "-arenaContact", scenario, "-sandboxOutput", str(report), "-logFile", str(report / f"{seat}.log")]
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


def measure(report):
    traces = []
    for seat in range(2):
        with (report / f"contact-{seat}.csv").open(encoding="utf-8-sig", newline="") as stream:
            traces.append([{k: float(v) for k, v in row.items()} for row in csv.DictReader(stream)])
    tracks = [{r["authorityTick"]: (r["authorityX"], r["authorityVx"]) for r in rows} for rows in traces]
    common = tracks[0].keys() & tracks[1].keys()
    if len(common) < 20 or any(tracks[0][tick] != tracks[1][tick] for tick in common):
        raise ValueError("Insufficient matching authoritative samples on A and B")
    a = traces[0]
    hit = next(i for i, r in enumerate(a) if r["contact"])
    # Compare on B's displayed timeline. A real reversal can fall anywhere between
    # two snapshots, so only include samples up to the last observed forward step.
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
    releases = sum(p["contact"] > q["contact"] for p, q in zip(window, window[1:]))
    slowing = sum(not r["contact"] and r["netTick"] + .01 < r["shownTick"] < r["predTick"] - .01 for r in window)
    recontacts = [abs(q["shownX"] - p["shownX"]) * 1000 for p, q in zip(window, window[1:])
                  if p["contact"] < q["contact"]]
    rejoined = any(not r["contact"] and abs(r["netTick"] - r["shownTick"]) < .00001 for r in window)
    if not recontacts and not rejoined:
        raise ValueError("Transition neither rejoined the network timeline nor re-established contact")
    backwards = [max(0, p["shownX"] - q["shownX"]) * 1000 for p, q in zip(window, window[1:])]
    if not releases or not slowing or len(window) < 10 or window[-1]["shownX"] <= window[0]["shownX"]:
        raise ValueError("Missing forward motion, contact, or release coverage")
    result = {"frames": len(window), "releases": releases, "slowedFrames": slowing, "commonSnapshots": len(common),
              "firstContactPredictedTick": window[0]["predTick"], "lastForwardAuthorityTick": end,
              "recontacts": len(recontacts), "maxRecontactJumpMm": max(recontacts, default=0), "rejoined": rejoined,
              "maxBackwardsMm": max(backwards), "totalBackwardsMm": sum(backwards)}
    return result


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("report", type=Path)
    parser.add_argument("--player", type=Path, help="omit to analyze an existing pair of traces")
    parser.add_argument("--port", type=int, default=19082)
    parser.add_argument("--scenario", choices=["push", "reverse"], required=True)
    args = parser.parse_args()
    out = args.report.resolve()
    if args.player:
        play(args.player.resolve(), args.port, args.scenario, out)
    result = measure(out)
    print(json.dumps(result, indent=2))
    if result["maxRecontactJumpMm"] > .1:
        raise SystemExit("Recontact did not start from the last displayed position")
    if result["totalBackwardsMm"] > .1:
        raise SystemExit("B moved backwards while rolling forward")
