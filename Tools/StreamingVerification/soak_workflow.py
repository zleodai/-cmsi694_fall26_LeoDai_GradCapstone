"""Windows HTTP/SQLite soak regression using the built PlayerFixture and web app.

Run after building both projects: python soak_workflow.py path/to/PlaytestOps.Web.exe path/to/PlayerFixture.exe
The regular five-minute duration is exercised with synthetic game data and real OS processes.
"""
import hashlib
import http.cookiejar
import json
import os
from pathlib import Path
import re
import shutil
import socket
import sqlite3
import stat
import statistics
import subprocess
import sys
import tempfile
import time
from urllib import error, parse, request
import uuid


def require(condition, message):
    if not condition:
        raise AssertionError(message)


def until(read, timeout=25):
    end = time.monotonic() + timeout
    while time.monotonic() < end:
        value = read()
        if value:
            return value
        time.sleep(0.25)
    raise TimeoutError(f"Timed out waiting for {read.__name__}")


class NoRedirect(request.HTTPRedirectHandler):
    def redirect_request(self, *args):
        return None


def available_origin():
    with socket.socket() as listener:
        listener.bind(("127.0.0.1", 0))
        return f"http://127.0.0.1:{listener.getsockname()[1]}"


def run(web_exe, fixture_exe):
    scratch = Path(tempfile.mkdtemp(prefix="PlaytestOps-soak-http-"))
    print(f"Evidence: {scratch}", flush=True)
    app = scratch / "host"
    shutil.copytree(web_exe.parent, app)
    db = scratch / "test.sqlite"
    base = available_origin()
    client = request.build_opener(request.HTTPCookieProcessor(http.cookiejar.CookieJar()), NoRedirect())
    log = (scratch / "dashboard.log").open("wb")

    def rows(sql, parameters=()):
        with sqlite3.connect(db) as conn:
            return conn.execute(sql, parameters).fetchall()

    def send(path, fields=None, origin=base):
        data = parse.urlencode(fields).encode() if fields is not None else None
        req = request.Request(origin + path, data=data, headers={"Origin": origin})
        try:
            res = client.open(req, timeout=10)
        except error.HTTPError as response:
            res = response
        with res:
            return res.status, res.read().decode(), res.headers

    def ready(origin):
        try:
            return send("/Soaks", origin=origin)[0] == 200
        except (OSError, error.URLError):
            return False

    def host(origin=base):
        env = dict(os.environ, ASPNETCORE_URLS=origin, ASPNETCORE_ENVIRONMENT="Development",
                   ConnectionStrings__DefaultConnection="Data Source=" + str(db),
                   PLAYTESTOPS_FIXTURE_SOAK="1", Logging__LogLevel__Default="Warning")
        child = subprocess.Popen([str(app / web_exe.name), "--contentRoot", str(scratch)], env=env, cwd=app,
                                 stdout=log, stderr=subprocess.STDOUT, creationflags=subprocess.CREATE_NO_WINDOW)
        try:
            until(lambda: ready(origin))
        except BaseException:
            child.kill()
            child.wait()
            raise
        return child

    def approved(invalid=False):
        build = uuid.uuid4().hex
        dest = scratch / "Builds" / "PlaytestOps" / build
        dest.mkdir(parents=True)
        for source in fixture_exe.parent.iterdir():
            if source.is_file():
                shutil.copy2(source, dest / ("Player.exe" if source == fixture_exe else source.name))
        if invalid:
            (dest / "Player.exe").write_bytes(b"Not a Windows program")
        guid = uuid.uuid4().hex
        marker = dict(protocolVersion=1, packageVersion="0.1.0", buildGuid=guid, capture="framebuffer",
                      input="input-system", transport="webrtc", launchProfiles=["arena-kcp", "arena-soak-v1"])
        (dest / "playtestops-streaming.json").write_text(json.dumps(marker))
        files = [dict(path=p.name, bytes=p.stat().st_size, sha256=hashlib.sha256(p.read_bytes()).hexdigest())
                 for p in dest.iterdir() if p.is_file()]
        manifest = dest / "build-manifest.json"
        manifest.write_text(json.dumps(dict(protocolVersion=1, buildId=build, result="Succeeded", totalErrors=0,
            artifactListTruncated=False, activeTarget="StandaloneWindows64", revision="fixture", buildGuid=guid, artifacts=files)))
        values = {r[1]: ("" if r[2] == "TEXT" else 0) for r in rows("pragma table_info(UnityBuilds)") if r[3]}
        values.update(Id=build, RequestKey=build, ProjectId="fixture", ProjectName="Soak HTTP fixture", Revision="fixture",
                      State="Succeeded", ActiveTarget="StandaloneWindows64", OutputPath=str(dest),
                      ExecutablePath=str(dest / "Player.exe"), ManifestPath=str(manifest))
        for col in ("RequestedAt", "LastUpdateAt", "FinishedAt"):
            values[col] = "2026-01-01 00:00:00"
        rows(f"INSERT INTO UnityBuilds ({','.join(values)}) VALUES ({','.join('?' * len(values))})", tuple(values.values()))
        return build

    def token(origin=base):
        page = send("/Soaks", origin=origin)[1]
        return re.search(r'name="__RequestVerificationToken"[^>]*value="([^"]+)"', page).group(1)

    def form(build, count=2):
        return dict(__RequestVerificationToken=token(), RequestKey=uuid.uuid4().hex, BuildId=build,
                    PlayerCount=count, DurationMinutes=5, Seed=38, MemoryGrowthMiB=256, CpuPercent=90, ClientP95RttMs=250)

    def start(fields):
        status, _, headers = send("/Soaks?handler=Start", fields)
        require(status == 302, f"Expected start redirect, received {status}")
        return parse.parse_qs(parse.urlparse(headers["Location"]).query)["id"][0]

    def summary(key):
        return json.loads(send(f"/Soaks?handler=Summary&id={key}")[1])

    def state(key, expected, timeout=25):
        until(lambda: summary(key)["state"] == expected, timeout)
        return summary(key)

    def samples(key):
        return rows("select count(*) from SoakSamples where RunId=?", (key,))[0][0]

    def assert_exited(key, count):
        receipts = rows("select ProcessId,ExitedUtc,CleanupOutcome from SoakParticipants where RunId=?", (key,))
        require(len(receipts) == count and all(pid and utc and outcome for pid, utc, outcome in receipts), "Exit receipts missing")

    process = host()
    try:
        build = approved()
        require("Soak HTTP fixture" in send("/Soaks")[1], "Approved build listing missing")
        require(send("/Soaks?handler=Summary&id=unknown")[0] == 404, "Missing run accepted")
        require(send("/Soaks?handler=Start", {"BuildId": build})[0] == 400, "Missing antiforgery accepted")
        require(send("/Soaks?handler=Start", form(build, 1))[0] == 400, "Unsupported player count accepted")
        require(send("/Soaks?handler=Start", dict(form(build), DurationMinutes=0))[0] == 400, "Invalid duration accepted")
        require(rows("select count(*) from SoakRuns")[0][0] == 0, "Idle or invalid request inserted a run")
        bad = approved(invalid=True)
        require(send("/Soaks?handler=Start", form(bad))[0] == 409, "Invalid executable reported a successful launch")
        args = form(build)
        live = start(args)
        require(start(args) == live, "Repeat submit created a second run")
        require(send("/Soaks?handler=Start", form(build))[0] == 409, "Competing launch accepted")
        state(live, "Running")
        until(lambda: samples(live) >= 4)
        require(send(f"/Soaks?handler=Progress&id={live}")[0] == 200, "Progress partial failed")
        timeline_url = f"/Soaks?handler=Timeline&id={live}&playerIndex=0"
        timeline = json.loads(send(timeline_url)[1])
        require(timeline["sampleSeconds"] == 1 and not timeline["graphicsEnabled"], "Unexpected sampling mode")
        points = timeline["samples"]
        require(len(points) >= 2 and all(p["utc"].endswith("Z") and p["gpuPercent"] is None for p in points),
                "Headless telemetry needs UTC timestamps and explicitly unavailable GPU readings")
        require(any(p["workingSetMiB"] > 0 for p in points if p["workingSetMiB"] is not None),
                "No working-set measurements")
        cursor = points[0]["sequence"]
        newer = json.loads(send(f"{timeline_url}&afterSequence={cursor}")[1])["samples"]
        require(newer and all(p["sequence"] > cursor for p in newer), "Timeline cursor repeated a sample")
        logs_url = f"/Soaks?handler=Logs&id={live}&playerIndex=0&fromSeconds=0&toSeconds=300"
        entries = json.loads(send(logs_url)[1])["entries"]
        require(any(e["kind"] == "Started" and e["playerIndex"] is None for e in entries), "Missing shared start event")
        require(all(e["playerIndex"] in (None, 0) and e["utc"].endswith("Z") for e in entries), "Wrong player or timestamp")
        require(any(e["message"] == "Fixture sampled warning\nFixture.Begin()" and e["severity"] == "warning" and
                    e["timestampSource"] == "player" for e in entries), "Source-timed runtime warning missing from timeline")
        require(send(f"{logs_url}&severity=invalid")[0] == 400, "Unknown severity accepted")
        require(send(f"/Soaks?handler=Timeline&id={live}&playerIndex=4")[0] == 400, "Unknown player accepted")
        # Reproduce a denied replace on Windows and check that the same client's producer recovers.
        instance = rows("select InstanceId from SoakParticipants where RunId=? and PlayerIndex=1", (live,))[0][0]
        snapshot = scratch / "App_Data" / "Streaming" / live / instance / "soak-state.json"
        snapshot.chmod(stat.S_IREAD)
        try:
            before = json.loads(snapshot.read_text())["cycles"]
            time.sleep(1.5)
            require(json.loads(snapshot.read_text())["cycles"] == before, "Fixture ignored read-only snapshot")
        finally:
            snapshot.chmod(stat.S_IREAD | stat.S_IWRITE)
        until(lambda: json.loads(snapshot.read_text())["cycles"] > before, timeout=12)
        sibling_origin = available_origin()
        sibling = host(sibling_origin)
        try:
            status, _, _ = send(f"/Soaks?handler=Cancel&id={live}", {"__RequestVerificationToken": token(sibling_origin)}, sibling_origin)
            require(status == 409 and summary(live)["state"] == "Running", "Sibling dashboard disturbed another host's active run")
        finally:
            sibling.kill()
            sibling.wait()
        process.kill()
        process.wait()
        process = host()
        recovered = state(live, "Finished")
        require(recovered["verdict"] == "Interrupted" and samples(live) >= 4, "Crash recovery lost partial evidence")
        assert_exited(live, 2)
        cancelled = start(form(build))
        state(cancelled, "Running")
        for _ in range(2):
            require(send(f"/Soaks?handler=Cancel&id={cancelled}", {"__RequestVerificationToken": token()})[0] == 302,
                    "Cancel retry failed")
        require(state(cancelled, "Finished")["verdict"] == "Cancelled", "Cancellation verdict lost")
        assert_exited(cancelled, 2)
        failed = start(form(build))
        state(failed, "Running")
        group = scratch / "App_Data" / "Streaming" / failed
        for path in group.iterdir():
            (path / "fixture-error").touch()
            (path / "fixture-disconnect").touch()
        until(lambda: rows("select count(*) from SoakEvents where RunId=? and Kind='Unity error'", (failed,))[0][0])
        if summary(failed)["state"] == "Running":
            (next(group.iterdir()) / "exit-now").touch()
        require(state(failed, "Finished")["verdict"] == "Failed", "Player failure reported as passing")
        require(rows("select count(*) from SoakEvents where RunId=? and Kind='Gameplay disconnect'", (failed,))[0][0], "Gameplay event missing")
        assert_exited(failed, 2)
        # Restore the precise durable state between report persistence and cleanup finalization.
        original_report = rows("select ReportJson from SoakRuns where Id=?", (failed,))[0][0]
        process.kill()
        process.wait()
        rows("update SoakRuns set State='CleaningUp', FinishedUtc=null, CleanupOutcome='Pending' where Id=?", (failed,))
        process = host()
        recovered_report = state(failed, "Finished")
        require(recovered_report["verdict"] == "Failed" and recovered_report["cleanupOutcome"] == "Recovery confirmed" and
                rows("select ReportJson from SoakRuns where Id=?", (failed,))[0][0] == original_report,
                "Coordinator restart changed a final report during cleanup recovery")
        normal = start(form(build))
        state(normal, "Running")
        # Keep the browser disconnected through the normal measured interval.
        until(lambda: rows("select State from SoakRuns where Id=?", (normal,))[0][0] == "Finished", 360)
        report = summary(normal)
        require(report["verdict"] == "Passed" and report["cleanupOutcome"] == "Released", f"Unexpected normal verdict: {report}")
        rtts = rows("select ElapsedSeconds,GameRttUtc,GameRttMs from SoakSamples "
                    "where RunId=? and PlayerIndex=1 and GameRttMs is not null order by Sequence", (normal,))
        require(len(rtts) >= 270 and len({stamp for _, stamp, _ in rtts}) == len(rtts) and
                all(ms == 32 for _, _, ms in rtts), "Five-minute client RTT series is incomplete, stale, or inaccurate")
        intervals = [b[0] - a[0] for a, b in zip(rtts, rtts[1:])]
        require(abs(statistics.median(intervals) - 1) < 0.15, "Client RTT series is not sampled once per second")
        assert_exited(normal, 2)
        player = scratch / "Builds" / "PlaytestOps" / build / "Player.exe"
        with player.open("r+b"):
            pass
        for receipt in (scratch / "App_Data" / "Streaming" / normal).glob("*/fixture.json"):
            with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as probe:
                probe.setsockopt(socket.SOL_SOCKET, socket.SO_EXCLUSIVEADDRUSE, 1)
                probe.bind(("127.0.0.1", json.loads(receipt.read_text())["port"]))
        require(len(json.dumps(report).encode()) < 2048, "Normal proof summary exceeds 2 KiB")
        print(json.dumps(dict(verified=["validation", "idempotency", "source-timed warnings", "snapshot write recovery",
                                        "crash recovery", "cancel", "fault", "five-minute pass", "one-second client RTT"],
                              summary=report, evidence=str(scratch))))
    finally:
        if process.poll() is None:
            process.kill()
            process.wait()
        log.close()


if __name__ == "__main__":
    run(Path(sys.argv[1]).resolve(), Path(sys.argv[2]).resolve())
