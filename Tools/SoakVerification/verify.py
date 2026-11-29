"""Run one live Windows/KCP soak through the dashboard and emit a bounded verdict."""

import argparse
import ctypes
from ctypes import wintypes
from contextlib import ExitStack, closing
from datetime import datetime, timezone
from html.parser import HTMLParser
import http.cookiejar
import json
import os
from pathlib import Path
import re
import socket
import sqlite3
import sys
import time
from urllib.error import HTTPError
from urllib.parse import parse_qs, urlencode, urlsplit
from urllib.request import build_opener, HTTPCookieProcessor, Request


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


class SoakForm(HTMLParser):
    def __init__(self):
        super().__init__()
        self.start_form = False
        self.build_selector = False
        self.inputs = {}
        self.builds = []

    def handle_starttag(self, tag, attrs):
        field = dict(attrs)
        if tag == "form":
            self.start_form = "handler=start" in field.get("action", "").lower()
        elif self.start_form:
            if tag == "input" and field.get("name"):
                self.inputs[field["name"]] = field.get("value", "")
            if tag == "select":
                self.build_selector = field.get("name") == "BuildId"
            if tag == "option" and self.build_selector:
                self.builds.append(field.get("value"))

    def handle_endtag(self, tag):
        if tag == "form":
            self.start_form = False
        if tag == "select":
            self.build_selector = False


class Dashboard:
    def __init__(self, base):
        self.base = base.rstrip("/")
        address = urlsplit(self.base)
        require(address.scheme in ("http", "https") and
                address.hostname in ("127.0.0.1", "localhost", "::1") and
                address.path in ("", "/") and not (address.username or address.password or address.query),
                "--base must be the local dashboard origin.")
        self.client = build_opener(HTTPCookieProcessor(http.cookiejar.CookieJar()))
        self.form = SoakForm()
        with self.client.open(self.base + "/Soaks", timeout=20) as page:
            self.form.feed(page.read().decode("utf-8"))
        require(self.form.inputs.get("__RequestVerificationToken"), "No soak start form is available; check build admission.")

    def post(self, handler, fields, run_id=None):
        query = {"handler": handler}
        if run_id:
            query["id"] = run_id
        fields["__RequestVerificationToken"] = self.form.inputs["__RequestVerificationToken"]
        request = Request(self.base + "/Soaks?" + urlencode(query), data=urlencode(fields).encode(),
                          headers={"Origin": self.base}, method="POST")
        try:
            with self.client.open(request, timeout=150) as response:
                result = parse_qs(urlsplit(response.geturl()).query).get("id", [None])[0]
                require(result and re.fullmatch(r"[0-9a-f]{32}", result), f"{handler} did not return a run ID.")
                return result
        except HTTPError as error:
            body = error.read(96 * 1024).decode("utf-8", "replace")
            alert = re.search(r'role="alert"[^>]*>([^<]+)', body)
            message = alert.group(1).strip()[:300] if alert else error.reason
            raise RuntimeError(f"Dashboard {handler} returned HTTP {error.code}: {message}") from error

    def summary(self, run_id):
        query = urlencode({"handler": "Summary", "id": run_id})
        with self.client.open(self.base + "/Soaks?" + query, timeout=20) as response:
            return json.load(response)


class Windows:
    """Keep the actual OS process handles while the game is running to rule out PID reuse."""

    def __init__(self):
        self.kernel = ctypes.WinDLL("kernel32", use_last_error=True)
        self.open = self.kernel.OpenProcess
        self.open.argtypes = (wintypes.DWORD, wintypes.BOOL, wintypes.DWORD)
        self.open.restype = wintypes.HANDLE
        self.wait = self.kernel.WaitForSingleObject
        self.wait.argtypes = (wintypes.HANDLE, wintypes.DWORD)
        self.wait.restype = wintypes.DWORD
        self.close = self.kernel.CloseHandle
        self.close.argtypes = (wintypes.HANDLE,)
        self.times = self.kernel.GetProcessTimes
        self.times.argtypes = (wintypes.HANDLE,) + (ctypes.POINTER(wintypes.FILETIME),) * 4
        self.file = self.kernel.CreateFileW
        self.file.argtypes = (wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD, wintypes.LPVOID,
                              wintypes.DWORD, wintypes.DWORD, wintypes.HANDLE)
        self.file.restype = wintypes.HANDLE

    def retain_process(self, participant, stack):
        pid = participant["ProcessId"]
        handle = self.open(0x100000 | 0x1000, False, pid)  # SYNCHRONIZE and QUERY_LIMITED_INFORMATION
        if not handle:
            raise ctypes.WinError(ctypes.get_last_error())
        stack.callback(self.close, handle)
        times = [wintypes.FILETIME() for _ in range(4)]
        if not self.times(handle, *(ctypes.byref(value) for value in times)):
            raise ctypes.WinError(ctypes.get_last_error())
        created = ((times[0].dwHighDateTime << 32) + times[0].dwLowDateTime) / 10_000_000 - 11644473600
        recorded = datetime.fromisoformat(participant["ProcessStartedUtc"]).replace(tzinfo=timezone.utc).timestamp()
        require(abs(recorded - created) < 0.01, f"Player {pid} no longer has its recorded process identity.")
        require(self.wait(handle, 0) == 258, f"Player {pid} exited before the active-state check.")
        return handle

    def exclusively_readable(self, path):
        # OPEN_EXISTING with READ and no sharing checks the pin without modifying the artifact.
        handle = self.file(str(path), 0x80000000, 0, None, 3, 0, None)
        if handle == wintypes.HANDLE(-1).value:
            error = ctypes.get_last_error()
            if error in (32, 33):
                return False
            raise ctypes.WinError(error)
        self.close(handle)
        return True


def participant_rows(db, run_id):
    return db.execute("SELECT * FROM SoakParticipants WHERE RunId=? ORDER BY PlayerIndex", (run_id,)).fetchall()


def arena_states(app_data, run_id, players):
    states = []
    for player in players:
        directory = app_data / "Streaming" / run_id / player["InstanceId"]
        try:
            state = json.loads((directory / "arena-state.json").read_text(encoding="utf-8-sig"))
        except (OSError, json.JSONDecodeError):
            return []
        require(state["groupId"] == run_id and state["instanceId"] == player["InstanceId"] and
                state["index"] == player["PlayerIndex"], "Game observation did not match its owned participant.")
        states.append(state)
    return states


def verify_ports(ports):
    require(len(set(ports)) == len(ports), "Expected a distinct host port and a relay port per joining player.")
    with ExitStack() as stack:
        for port in ports:
            sock = stack.enter_context(socket.socket(socket.AF_INET, socket.SOCK_DGRAM))
            sock.setsockopt(socket.SOL_SOCKET, socket.SO_EXCLUSIVEADDRUSE, 1)
            sock.bind(("127.0.0.1", port))


def read_checkpoints(db, run_id):
    checks = {}
    for player, cycle, fingerprint in db.execute(
        "SELECT DISTINCT PlayerIndex,ActivityCycles,CheckpointHash FROM SoakSamples "
        "WHERE RunId=? AND ActivityCycles>0 AND CheckpointHash IS NOT NULL ORDER BY PlayerIndex, ActivityCycles",
        (run_id,)
    ):
        role = checks.setdefault(str(player), {})
        previous = role.setdefault(str(cycle), fingerprint)
        require(previous == fingerprint, f"Player {player} emitted two hashes for cycle {cycle}.")
    return checks


def compare_replay(prior, current):
    require(prior.get("accepted") and prior.get("verdict") == "Passed", "Replay reference must be a verified passing run.")
    require(prior["runId"] != current["runId"], "Replay reference must identify a different run.")
    for field in ("seed", "buildId", "playerCount", "scenario"):
        require(prior[field] == current[field], f"Replay reference differs on {field}.")
    result = []
    for index in range(current["playerCount"]):
        earlier = prior["checkpoints"].get(str(index), {})
        later = current["checkpoints"].get(str(index), {})
        common = sorted(earlier.keys() & later.keys(), key=int)
        require(len(common) >= 2, f"Player {index} has too few common cycle checkpoints to verify replay.")
        for cycle in common:
            require(earlier[cycle] == later[cycle], f"Player {index} replay diverged at cycle {cycle}.")
        result.append({"player": index, "matchingCycles": len(common), "first": int(common[0]), "last": int(common[-1])})
    return result


def execute(args, evidence):
    require(os.name == "nt", "Live ownership verification requires Windows.")
    dashboard = Dashboard(args.base)
    require(args.build in dashboard.form.builds, "The requested approved soak build is absent from the dashboard.")
    database = (args.database or args.app_data / "playtestops.db").resolve()
    require(database.is_file(), "The dashboard SQLite file does not exist. Supply --database for a custom connection.")
    windows = Windows()
    with ExitStack() as stack:
        db = stack.enter_context(closing(sqlite3.connect(database.as_uri() + "?mode=ro", uri=True, timeout=10)))
        db.row_factory = sqlite3.Row
        build = db.execute("SELECT ExecutablePath, ManifestPath, Revision FROM UnityBuilds WHERE Id=?", (args.build,)).fetchone()
        require(build is not None, "The database does not contain the selected dashboard build.")
        fields = dict(dashboard.form.inputs, BuildId=args.build, PlayerCount=args.players,
                      DurationMinutes=args.minutes, Seed=args.seed)
        if args.mode == "threshold":
            fields["ClientP95RttMs"] = 0
        run_id = dashboard.post("Start", fields)
        evidence.update(runId=run_id, revision=build["Revision"], reportUrl=args.base.rstrip("/") + "/Soaks?id=" + run_id)
        pins = [Path(build["ExecutablePath"]), Path(build["ManifestPath"])]
        deadline = time.monotonic() + args.minutes * 60 + 210
        handles = {}
        states = []
        injected = False
        finished = False
        try:
            while time.monotonic() < deadline:
                run = db.execute("SELECT * FROM SoakRuns WHERE Id=?", (run_id,)).fetchone()
                require(run is not None, "Run missing from the supplied database.")
                if run["State"] == "Finished":
                    finished = True
                    break
                if run["State"] == "Running":
                    players = participant_rows(db, run_id)
                    if not handles and len(players) == args.players and all(p["ProcessStartedUtc"] for p in players):
                        for player in players:
                            handles[player["ProcessId"]] = windows.retain_process(player, stack)
                        require(all(not windows.exclusively_readable(path) for path in pins),
                                "Expected both approved artifact and manifest pins during the run.")
                    if not states and handles:
                        states = arena_states(args.app_data, run_id, players)
                    if states and not injected and run["ElapsedSeconds"] >= 10:
                        if args.mode in ("error", "disconnect"):
                            client = players[1]["InstanceId"]
                            marker = args.app_data / "Streaming" / run_id / client / ("inject-soak-" + args.mode)
                            with marker.open("x", encoding="utf-8") as output:
                                output.write(run_id)
                        if args.mode == "cancel":
                            dashboard.post("Cancel", {}, run_id)
                        injected = True
                time.sleep(2 if not injected else 8)
            require(finished, "Dashboard did not finish and clean up before the verification deadline.")
        finally:
            if not finished:
                # This verifier owns only the request it submitted.
                dashboard.post("Cancel", {}, run_id)
                end = time.monotonic() + 40
                while time.monotonic() < end:
                    if db.execute("SELECT State FROM SoakRuns WHERE Id=?", (run_id,)).fetchone()[0] == "Finished":
                        break
                    time.sleep(2)

        summary = dashboard.summary(run_id)
        evidence.update(verdict=run["Verdict"], reason=run["StopReason"], scenario=run["Scenario"],
                        elapsedSeconds=round(run["ElapsedSeconds"], 2), dashboard=summary)
        require(summary["verdict"] == run["Verdict"] and run["ReportJson"], "The dashboard and persisted report disagree.")
        report = json.loads(run["ReportJson"])
        require(report["Verdict"] == summary["verdict"], "Saved report verdict differs from the dashboard.")
        evidence["report"] = report
        require(len(handles) == args.players and len(states) == args.players, "The expected live processes and ports were never observed.")
        require(run["CleanupOutcome"] == "Released", "Cleanup did not report resource release.")
        players = participant_rows(db, run_id)
        evidence["processes"] = [dict(p) for p in players]
        for p in players:
            require(p["CleanupOutcome"] == "Exited" and windows.wait(handles[p["ProcessId"]], 0) == 0,
                    f"Process {p['ProcessId']} exit proof is missing.")
        ports = [s["port"] for s in states]
        verify_ports(ports)
        require(all(windows.exclusively_readable(path) for path in pins), "The approved executable or manifest remains pinned.")
        evidence["cleanup"] = {"exitedProcesses": len(handles), "reboundPorts": ports,
                               "executableReleased": True, "manifestReleased": True}
        evidence["checkpoints"] = read_checkpoints(db, run_id)
        events = [dict(row) for row in db.execute("SELECT * FROM SoakEvents WHERE RunId=? ORDER BY Sequence", (run_id,))]
        evidence["events"] = events
        expected = {"pass": "Passed", "threshold": "Failed", "error": "Failed", "disconnect": "Failed", "cancel": "Cancelled"}
        require(run["Verdict"] == expected[args.mode], f"Expected {expected[args.mode]}, got {run['Verdict']}: {run['StopReason']}")
        if args.mode == "pass":
            require(run["ElapsedSeconds"] >= args.minutes * 60, "Run fell short of its requested duration.")
            require(len(report["Players"]) == args.players and not report["Findings"], "Passing report has incomplete coverage or violations.")
            require(all(evidence["checkpoints"].get(str(i)) for i in range(args.players)), "Missing seeded activity evidence for a player.")
            require(all(p["ActivityCycles"] > 0 and p["PeakPrivateMiB"] > 0 and p["MeanCpuPercent"] is not None
                        and (p["PlayerIndex"] == 0 or p["P95GameRttMs"] is not None) for p in report["Players"]),
                    "CPU, memory, game RTT, or activity is missing from the passed run.")
        elif args.mode == "threshold":
            require(any(f["Metric"] == "Client p95 RTT" and f["Limit"] == 0 and f["Observed"] > 0 and f["IsViolation"]
                        for f in report["Findings"]), "The deliberate per-client RTT threshold violation is absent.")
        elif args.mode == "error":
            require(any(e["PlayerIndex"] == 1 and e["Kind"] == "Unity error" and
                        "deliberately injected arena error" in e["Message"] for e in events), "The tagged client error is absent.")
        elif args.mode == "disconnect":
            require(any(e["PlayerIndex"] == 0 and e["Kind"] == "Gameplay disconnect" and
                        states[1]["playerName"] in e["Message"] for e in events),
                    "The host did not attribute the gameplay departure to the injected client.")
        if args.replay:
            evidence["replay"] = compare_replay(json.loads(args.replay.read_text(encoding="utf-8")), evidence)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--base", required=True, help="Loopback dashboard origin")
    parser.add_argument("--app-data", type=Path, required=True, help="Web App_Data containing the run's Streaming folder")
    parser.add_argument("--database", type=Path, help="Defaults to App_Data/playtestops.db")
    parser.add_argument("--build", required=True, help="Approved arena-soak-v1 build ID")
    parser.add_argument("--players", type=int, choices=range(2, 5), default=2)
    parser.add_argument("--minutes", type=int, default=5)
    parser.add_argument("--seed", type=int, default=38)
    parser.add_argument("--mode", choices=("pass", "error", "disconnect", "threshold", "cancel"), default="pass")
    parser.add_argument("--replay", type=Path, help="Compare same-seed shared cycle hashes against a prior evidence JSON")
    parser.add_argument("--out", type=Path, required=True, help="Local evidence JSON file or directory")
    args = parser.parse_args()
    if not 5 <= args.minutes <= 120:
        parser.error("--minutes must be 5–120")
    destination = args.out
    if destination.suffix.lower() != ".json":
        timestamp = datetime.now(timezone.utc).strftime("%Y%m%dT%H%M%S%fZ")
        destination = destination / f"soak-{args.mode}-{timestamp}.json"
    destination = destination.resolve()
    destination.parent.mkdir(parents=True, exist_ok=True)
    if destination.exists():
        parser.error("Choose a new evidence filename or an output directory.")
    evidence = {"mode": args.mode, "buildId": args.build, "seed": args.seed, "playerCount": args.players,
                "durationMinutes": args.minutes, "accepted": False}
    try:
        execute(args, evidence)
        evidence["accepted"] = True
    except Exception as error:
        evidence["error"] = str(error)[:1000]
    destination.write_text(json.dumps(evidence, indent=2, allow_nan=False), encoding="utf-8")
    summary = {key: evidence[key] for key in ("accepted", "mode", "runId", "verdict", "elapsedSeconds", "cleanup", "error")
               if key in evidence}
    summary["evidence"] = str(destination)
    print(json.dumps(summary, ensure_ascii=True))
    return 0 if evidence["accepted"] else 1


if __name__ == "__main__":
    sys.exit(main())
