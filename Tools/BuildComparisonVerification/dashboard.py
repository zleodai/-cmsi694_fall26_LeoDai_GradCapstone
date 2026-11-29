"""Build PlaytestOps.Web in Release, then run python Tools/BuildComparisonVerification/dashboard.py."""

from contextlib import closing, contextmanager
from datetime import datetime, timedelta
from html.parser import HTMLParser
from http.cookiejar import CookieJar
import json
import os
from pathlib import Path
import re
import sqlite3
import subprocess
import tempfile
import time
from urllib.error import HTTPError
from urllib.parse import urlencode
from urllib.request import build_opener, HTTPCookieProcessor, ProxyHandler, Request
from uuid import NAMESPACE_URL, uuid5


WEB_DLL = Path(__file__).resolve().parents[2] / "PlaytestOps.Web/bin/Release/net10.0/PlaytestOps.Web.dll"
EPOCH = datetime(2026, 1, 1)
PROJECT, OTHER_PROJECT, BUILD_A, BUILD_B, OTHER_BUILD, A, B, OTHER_SCENARIO, FOREIGN, EMPTY, OUTSIDE = (
    uuid5(NAMESPACE_URL, f"playtestops.comparison.fixture/{name}").hex
    for name in ("project", "project2", "build-a", "build-b", "other-build", "run-a", "run-b",
                 "scenario2", "foreign", "all-null", "outside-duration")
)


def check(condition, message):
    if not condition:
        raise AssertionError(message)


@contextmanager
def host(directory):
    """Kestrel allocates its port; all persisted test data and process output are temporary."""
    log = directory / "host.log"
    env = dict(os.environ, DOTNET_ENVIRONMENT="Development", ASPNETCORE_ENVIRONMENT="Development")
    args = ["dotnet", str(WEB_DLL), "--urls=http://127.0.0.1:0", f"--contentRoot={directory}",
            f"--ConnectionStrings:DefaultConnection=Data Source={directory / 'test.db'}",
            "--Logging:LogLevel:Default=Warning", "--Logging:LogLevel:Microsoft.Hosting.Lifetime=Information"]
    with log.open("wb") as output:
        process = subprocess.Popen(args, cwd=directory, env=env, stdout=output, stderr=subprocess.STDOUT,
                                   creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
        try:
            deadline = time.monotonic() + 45
            while time.monotonic() < deadline and process.poll() is None:
                content = log.read_text(encoding="utf-8", errors="replace")
                match = re.search(r"Now listening on: (http://127\.0\.0\.1:\d+)", content)
                if match:
                    yield Dashboard(match.group(1))
                    return
                time.sleep(0.15)
            raise RuntimeError("Temporary dashboard did not start.\n" + log.read_text(errors="replace")[-4000:])
        finally:
            if process.poll() is None:
                process.terminate()
                try:
                    process.wait(timeout=10)
                except subprocess.TimeoutExpired:
                    process.kill()
                    process.wait()


def insert(db, table, **fields):
    columns = ", ".join(fields)
    parameters = ", ".join("?" for _ in fields)
    db.execute(f"INSERT INTO {table} ({columns}) VALUES ({parameters})", tuple(fields.values()))


def seed(db):
    timestamp = EPOCH.isoformat()
    for project in (PROJECT, OTHER_PROJECT):
        insert(db, "UnityProjects", Id=project, Name=f"Fixture {project[:8]}", UnityVersion="6000.6.0f1",
               LastSyncedAt=timestamp)
    for build, project in ((BUILD_A, PROJECT), (BUILD_B, PROJECT), (OTHER_BUILD, OTHER_PROJECT)):
        insert(db, "UnityBuilds", Id=build, ProjectId=project, RequestKey=build, ProjectName="Fixture",
               SessionId="", TokenHash="", Revision="test-config", State="Succeeded", Phase="Finished",
               Message="", RequestedAt=timestamp, LastUpdateAt=timestamp, UnityVersion="6000.6.0f1",
               ActiveTarget="StandaloneWindows64", ProfilePath="", OutputPath="", ExecutablePath="",
               ManifestPath="", DurationSeconds=0, TotalBytes=0, TotalWarnings=0, TotalErrors=0, Sequence=0,
               LastLogSequence=0, TotalLogCharacters=0, LogsTruncated=0, DroppedLogCount=0)
    for run, build, project, scenario in ((A, BUILD_A, PROJECT, "arena"), (B, BUILD_B, PROJECT, "arena"),
                                          (EMPTY, BUILD_A, PROJECT, "arena"), (OUTSIDE, BUILD_A, PROJECT, "arena"),
                                          (OTHER_SCENARIO, BUILD_A, PROJECT, "lobby"),
                                          (FOREIGN, OTHER_BUILD, OTHER_PROJECT, "arena")):
        changed = run == B
        machine = {"MachineId": "host-b" if changed else "host-a", "OperatingSystem": "Fixture OS",
                   "CpuModel": "Fixture CPU", "LogicalProcessors": 4, "PhysicalMemoryBytes": 8 * 1024**3,
                   "GpuModels": "Fixture GPU"}
        insert(db, "SoakRuns", Id=run, RequestKey=run, BuildId=build, ProjectId=project, Scenario=scenario,
               GroupId=run, PlayerCount=2, DurationMinutes=1, Seed=42 if changed else 38, GraphicsEnabled=1,
               MachineSetupJson=json.dumps(machine), ThresholdsJson='{"SampleSeconds":5,"WarmupSeconds":10}',
               CreatedUtc=timestamp, ElapsedSeconds=60, State="Finished", Verdict="Passed", StopReason="",
               CleanupOutcome="", ReportJson="", AdmissionSlot=1)
        for player in (0, 1):
            insert(db, "SoakParticipants", RunId=run, PlayerIndex=player, InstanceId=f"fixture-{player}",
                   Role="Host" if player == 0 else "Client", CleanupOutcome="Exited")
            if run == EMPTY:
                insert(db, "SoakSamples", RunId=run, PlayerIndex=player, Sequence=0, Utc=timestamp, ElapsedSeconds=30)
                continue
            if run == OUTSIDE:
                for sequence, elapsed in enumerate((-1, 61)):
                    utc = (EPOCH + timedelta(seconds=elapsed)).isoformat()
                    insert(db, "SoakSamples", RunId=run, PlayerIndex=player, Sequence=sequence, Utc=utc,
                           ElapsedSeconds=elapsed, CpuPercent=10)
                continue
            for sequence in range(13):
                elapsed = sequence * 5
                utc = (EPOCH + timedelta(seconds=elapsed)).isoformat()
                insert(db, "SoakSamples", RunId=run, PlayerIndex=player, Sequence=sequence, Utc=utc,
                       ElapsedSeconds=elapsed, PrivateBytes=(120 if changed else 100) * 1024**2,
                       WorkingSetBytes=75 * 1024**2, CpuPercent=15 if changed else 10,
                       GpuPercent=None if changed and player == 1 else 30,
                       GameRttMs=20 if player == 1 else None, GameRttUtc=utc if player == 1 else None,
                       Errors=int(changed and sequence == 12), Disconnects=0)


class Page(HTMLParser):
    """Capture the served controls and metric cells, grouped by player and metric."""

    def __init__(self, body):
        super().__init__()
        self.body = body
        self.rows = {}
        self.selects = {}
        self.selected = {}
        self.save_fields = {}
        self.select = self.player = self.row = self.cell = None
        self.in_save = False
        self.feed(body)

    def handle_starttag(self, tag, attrs):
        attrs = dict(attrs)
        if tag == "form":
            self.in_save = "handler=SaveBaseline" in attrs.get("action", "")
        elif tag == "input" and self.in_save:
            self.save_fields[attrs["name"]] = attrs.get("value", "")
        elif tag == "select":
            self.select = attrs["name"]
            self.selects[self.select] = []
        elif tag == "option" and self.select:
            value = attrs.get("value", "")
            if value:
                self.selects[self.select].append(value)
                if "selected" in attrs:
                    self.selected[self.select] = value
        elif tag == "h3" and attrs.get("id", "").startswith("comparison-player-"):
            self.player = int(attrs["id"].split("-")[-1])
        elif tag == "tr" and self.player is not None:
            self.row = []
        elif tag in ("th", "td") and self.row is not None:
            self.cell = []

    def handle_data(self, data):
        if self.cell is not None:
            self.cell.append(data)

    def handle_endtag(self, tag):
        if tag == "form":
            self.in_save = False
        elif tag == "select":
            self.select = None
        elif tag in ("th", "td") and self.cell is not None:
            self.row.append(" ".join(" ".join(self.cell).split()))
            self.cell = None
        elif tag == "tr" and self.row:
            self.rows[self.player, self.row[0]] = self.row[1:]
            self.row = None


class Dashboard:
    def __init__(self, origin):
        self.origin = origin
        self.cookies = CookieJar()
        self.client = build_opener(ProxyHandler({}), HTTPCookieProcessor(self.cookies))

    def get(self, remote_host=False, **selection):
        url = self.origin + "/CompareRuns?" + urlencode(selection)
        request = Request(url, headers={"Host": "dashboard.test"} if remote_host else {})
        with self.client.open(request, timeout=10) as response:
            return Page(response.read().decode())

    def save(self, fields, expected=200, remote_host=False):
        headers = {"Origin": self.origin}
        if remote_host:
            # Exercise the remote Host guard on loopback with a valid token and its matching cookie.
            headers = {"Host": "dashboard.test", "Origin": "http://dashboard.test",
                       "Cookie": "; ".join(f"{c.name}={c.value}" for c in self.cookies)}
        request = Request(self.origin + "/CompareRuns?handler=SaveBaseline",
                          data=urlencode(fields).encode(), headers=headers)
        try:
            response = self.client.open(request, timeout=10)
        except HTTPError as error:
            response = error
        with response:
            check(response.status == expected, f"Save returned {response.status}, expected {expected}")
            return Page(response.read().decode())


def verify(app):
    pair = dict(projectId=PROJECT, baselineId=A, candidateId=B)
    page = app.get(**pair)
    check(set(page.selects["baselineId"]) == {A, B, OTHER_SCENARIO},
          "Baseline selector admitted an unmeasured or foreign run")
    check(set(page.selects["candidateId"]) == {B}, "Candidate selector admitted an incompatible run")
    check(page.selected["candidateId"] == B and page.selected["baselineId"] == A, "Wrong run pair selected")
    for metric, expected in {
        "Mean CPU": ("10%", "15%", "+5 pp", "+50% relative"),
        "Peak private memory": ("100 MiB", "120 MiB", "+20 MiB", "+20% relative"),
        "Peak working set": ("75 MiB", "75 MiB", "0 MiB", "0% relative"),
        "Unity errors": ("0", "1", "+1", "zero baseline"),
    }.items():
        first, second, delta = page.rows[0, metric]
        check(all(value in cell for value, cell in zip(expected, (first, second, delta, delta))),
              f"Unexpected {metric} readings: {(first, second, delta)}")
        check("13 samples" in first and "100% coverage" in first, f"Missing {metric} sample evidence")
    rtt = page.rows[1, "Client p95 game RTT"]
    check("20 ms" in rtt[0] and "20 ms" in rtt[1] and "0 ms" in rtt[2], "Client game RTT changed")
    gpu = page.rows[1, "Mean GPU"]
    check("30%" in gpu[0] and "Unavailable" in gpu[1] and "0 samples" in gpu[1] and "Unavailable" in gpu[2],
          "Missing candidate GPU was treated as measured")
    for text in (BUILD_A, BUILD_B, "Machine setup differs", "Scenario seed differs", "sample coverage"):
        check(text in page.body, f"Missing comparison context: {text}")
    for candidate, reason in ((A, "two different runs"), (FOREIGN, "selected project"),
                              (OTHER_SCENARIO, "same workload and scenario")):
        invalid = app.get(projectId=PROJECT, baselineId=A, candidateId=candidate)
        check(not invalid.rows and reason in invalid.body, f"Invalid candidate {candidate} was compared")

    check(page.save_fields.get("__RequestVerificationToken"), "Unavailable local save form")
    remote = app.get(remote_host=True, **pair)
    check(remote.rows == page.rows and not remote.save_fields, "Remote view or save controls are incorrect")
    app.save(page.save_fields, expected=403, remote_host=True)
    app.save(dict(page.save_fields, candidateId=FOREIGN), expected=400)
    for run in (EMPTY, OUTSIDE):
        invalid = app.get(projectId=PROJECT, baselineId=A, candidateId=run)
        check(not invalid.rows and 'role="alert"' in invalid.body, f"Unmeasured run {run} accepted as a candidate")
        invalid = app.get(projectId=PROJECT, baselineId=run)
        check(not invalid.save_fields and 'role="alert"' in invalid.body, f"Unmeasured run {run} accepted as a baseline")
        app.save(dict(page.save_fields, baselineId=run), expected=400)
        app.save(dict(page.save_fields, candidateId=run), expected=400)
    after = app.get(projectId=PROJECT, candidateId=B)
    check("baselineId" not in after.selected, "A rejected write changed the saved baseline")
    check(set(after.selects["baselineId"]) == {A}, "Report entry did not offer the correct baseline")
    app.save(page.save_fields)
    check(app.get(projectId=PROJECT, candidateId=B).selected["baselineId"] == A, "Saved baseline lost")
    app.save(app.get(projectId=PROJECT, baselineId=OTHER_SCENARIO).save_fields)
    app.save(app.get(projectId=OTHER_PROJECT, baselineId=FOREIGN).save_fields)
    app.save(app.get(projectId=PROJECT, baselineId=B, candidateId=A).save_fields)


def main():
    check(WEB_DLL.is_file(), f"Build the Release dashboard before running this check: {WEB_DLL}")
    with tempfile.TemporaryDirectory(prefix="playtestops-comparison-") as scratch:
        directory = Path(scratch)
        with host(directory) as app:
            check("No measured runs yet" in app.get().body, "Expected an empty migrated database")
            with closing(sqlite3.connect(directory / "test.db")) as db, db:
                db.execute("PRAGMA foreign_keys=ON")
                seed(db)
            verify(app)
        with host(directory) as restarted:
            pair = restarted.get(projectId=PROJECT, candidateId=A)
            check(pair.selected["baselineId"] == B and pair.selected["candidateId"] == A and pair.rows,
                  "Baseline replacement did not survive restart")
            for project, run in ((PROJECT, OTHER_SCENARIO), (OTHER_PROJECT, FOREIGN)):
                page = restarted.get(projectId=project, candidateId=run)
                check(page.selected["baselineId"] == run and "candidateId" not in page.selected,
                      "A different project or scenario lost its saved baseline")
    print("PASS: measured deltas and coverage, setup warnings, incompatible or unmeasured runs, local save, scoped replacement and restart.")


if __name__ == "__main__":
    main()
