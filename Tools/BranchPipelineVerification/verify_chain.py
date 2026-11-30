"""Verify a completed Main -> Staging -> Prod qualification against the dashboard and UVCS."""

import argparse
import hashlib
import json
import re
import subprocess
import tempfile
import xml.etree.ElementTree as ET
from pathlib import Path
from urllib.parse import parse_qs, urlencode, urlsplit
from urllib.request import ProxyHandler, build_opener


def require(condition, message):
    if not condition:
        raise ValueError(message)


def passed_steps(run, kinds):
    require(run["status"] == "Passed", f"Pipeline {run['id']} finished as {run['status']}")
    steps = run["steps"]
    require([s["kind"] for s in steps] == kinds, "Unexpected qualification steps or order")
    require(all(s["status"] == "Passed" for s in steps), "A required step did not pass")
    return steps


def verify_run_bindings(repository, bindings, runs):
    for run in runs:
        binding_id = run.get("bindingId")
        matches = [binding for binding in bindings if binding["id"] == binding_id]
        require(len(matches) == 1, f"Run {run['id']} has no unique configured binding: {binding_id}")
        binding = matches[0]
        require(binding["repository"] == repository, f"Run {run['id']} belongs to another repository")
        require(run.get("bindingIdentity") and run["bindingIdentity"] == binding.get("identity"),
                f"Run {run['id']} has a changed or unverifiable binding; use the matching dashboard and configuration")


def local_origin(value):
    parsed = urlsplit(value)
    require(parsed.scheme in ("http", "https") and parsed.hostname in ("localhost", "127.0.0.1", "::1"),
            "Use the local PlaytestOps dashboard")
    require(not parsed.username and not parsed.password and parsed.path in ("", "/")
            and not parsed.query and not parsed.fragment, "Expected a dashboard origin")
    return value.rstrip("/")


def report_id(step, path):
    report = urlsplit(step["reportUrl"])
    require(not report.netloc and report.path == path, f"Unexpected {path} report link")
    return parse_qs(report.query)["id"][0]


def cm(workspace, *args):
    return subprocess.run(["cm", *args], cwd=workspace, check=True, capture_output=True,
                          encoding="utf-8-sig", timeout=90).stdout


def branch_for_revision(workspace, repository, revision):
    require(isinstance(revision, int) and revision >= 0, "Invalid UVCS changeset")
    require(re.fullmatch(r"[\w. @:-]+", repository), "Invalid UVCS repository name")
    result = cm(workspace, "find", "changeset", f"where changesetid = {revision} on repository '{repository}'",
                "--xml", "--encoding=utf-8")
    matches = ET.fromstring(result).findall("CHANGESET")
    require(len(matches) == 1, f"Missing changeset {revision}")
    return matches[0].findtext("BRANCH")


def verify_merge(workspace, repository, source, destination, branch):
    result = cm(workspace, "find", "merge", f"where srcchangeset = {source} on repository '{repository}'",
                "--xml", "--encoding=utf-8")
    links = ET.fromstring(result).findall("MERGE")
    require(any(row.findtext("TYPE") == "merge" and row.findtext("DSTBRANCH") == "br:" + branch
                and row.findtext("SRCCHANGESET") == str(source) and row.findtext("DSTCHANGESET") == str(destination)
                for row in links), f"UVCS has no merge linking changesets {source} and {destination}")


def verify_content(workspace, repository, source, target):
    left, right = (f"cs:{revision}@{repository}" for revision in (source, target))
    # A reverted file can have a new revision ID while its bytes match the original.
    manifest_format = "--format={wkpath}\t{type}\t{chmod}\t{symlinktarget}\t{hashalgorithm}\t{hash}"
    manifests = [sorted(cm(workspace, "ls", "/", "-R", "--symlink", "--tree=" + tree, manifest_format).splitlines())
                 for tree in (left, right)]
    require(manifests[0] and manifests[0] == manifests[1], f"UVCS trees differ between {source} and {target}")
    changes = cm(workspace, "diff", left, right, "--format={status}|{type}|{baserevid}|{revid}")
    with tempfile.TemporaryDirectory() as scratch:
        for line in changes.splitlines():
            status, kind, old, new = line.split("|")
            require(status == "C" and kind in ("F", "B") and old.isdecimal() and new.isdecimal(),
                    f"Unexpected structural change between {source} and {target}")
            hashes = []
            for name, revision in (("original", old), ("promoted", new)):
                path = Path(scratch) / name
                cm(workspace, "cat", f"revid:{revision}@{repository}", "--raw", "--file=" + str(path))
                with path.open("rb") as file:
                    hashes.append(hashlib.file_digest(file, "sha256").digest())
                path.unlink()
            require(hashes[0] == hashes[1], f"Different file contents between {source} and {target}")


def verify_build(manifest, workspace, repository, staging, build):
    build_id = build["buildId"]
    require(re.fullmatch(r"[a-f0-9]{32}", build_id) and manifest["buildId"] == build_id, "Wrong build manifest")
    source = f"{repository}\n{staging['branch']}\n{staging['revision']}".encode()
    require(manifest["sourceRevision"] == hashlib.sha256(source).hexdigest(), "Build belongs to another changeset")
    require(manifest["activeTarget"] == "StandaloneWindows64" and manifest["result"] == "Succeeded"
            and manifest["totalErrors"] == 0 and manifest["artifactListTruncated"] is False, "Incomplete Windows build")
    root = (workspace / "Builds" / "PlaytestOps" / build_id).resolve()
    files = set()
    hashed = set()
    for artifact in manifest["artifacts"]:
        name = artifact["path"]
        path = (root / name).resolve()
        require(path.is_relative_to(root) and name.casefold() not in files, "Invalid build artifact path")
        files.add(name.casefold())
        require(path.stat().st_size == artifact["bytes"], f"Artifact size differs for {name}")
        if artifact["sha256"]:
            with path.open("rb") as data:
                require(hashlib.file_digest(data, "sha256").hexdigest() == artifact["sha256"], f"Artifact hash differs for {name}")
            hashed.add(name.casefold())
    require({"player.exe", "playtestops-streaming.json"} <= hashed, "Missing player or test capability hashes")
    return {"id": build_id, "sourceRevision": manifest["sourceRevision"], "verifiedSizes": len(files), "verifiedHashes": len(hashed),
            "unityVersion": manifest["unityVersion"], "errors": manifest["totalErrors"], "warnings": manifest["totalWarnings"]}


def verify(args):
    origin = local_origin(args.url)
    http = build_opener(ProxyHandler({}))

    def read(path):
        with http.open(origin + path, timeout=30) as response:
            return json.load(response)

    for value in (args.main_run, args.staging_run):
        require(re.fullmatch(r"[a-fA-F0-9]{32}", value), "Invalid pipeline run ID")
    main = read("/api/pipelines/runs/" + args.main_run)
    staging = read("/api/pipelines/runs/" + args.staging_run)
    verify_run_bindings(args.repository, read("/api/pipelines")["bindings"], (main, staging))
    edit, play, to_staging = passed_steps(main, ["EditMode", "PlayMode", "Promote"])
    build, load_step, soak_step, to_prod = passed_steps(staging, ["Build", "Load", "Soak", "Promote"])
    require(main["branch"] == args.main_branch and staging["branch"] == args.staging_branch,
            "Unexpected branch on dashboard")
    require(staging["revision"] == to_staging["targetRevision"], "Staging did not test Main's promotion")
    require(to_staging["target"] == staging["branch"] and to_prod["target"] == args.prod_branch,
            "Dashboard promotion destination differs from requested branches")
    for step in (edit, play):
        path = f"/api/pipelines/runs/{main['id']}/evidence/{step['id']}/test-results.xml"
        with http.open(origin + path, timeout=30) as response:
            root = ET.parse(response).getroot()
        cases = root.findall(".//test-case")
        require(root.get("result") == "Passed" and cases and all(case.get("result") == "Passed" for case in cases),
                f"{step['kind']} XML does not contain exclusively passing cases")
        step["verifiedTestCases"] = [case.get("fullname") for case in cases]

    manifest = read(f"/api/pipelines/runs/{staging['id']}/evidence/{build['id']}/build-manifest.json")
    build_evidence = verify_build(manifest, args.workspace, args.repository, staging, build)

    load = read("/Loads?" + urlencode({"handler": "Summary", "id": report_id(load_step, "/Loads")}))
    soak = read("/Soaks?" + urlencode({"handler": "Summary", "id": report_id(soak_step, "/Soaks")}))
    for report in (load, soak):
        require(report["state"] == "Finished" and report["verdict"] == "Passed", "A workload did not pass")
        require(report["cleanupOutcome"] == "Released", "A workload did not release its processes")
        require(report["buildId"] == build["buildId"], "A workload used a different build")
    require([s["target"] for s in load["stages"]] == args.players, "Unexpected load ramp")
    for stage in load["stages"]:
        require(stage["verdict"] == "Passed" and stage["active"] == stage["target"] and stage["measuredSeconds"] > 0
                and stage["errors"] == 0, f"Load stage failed its activity or error gate: {stage['target']}")
    require(soak["playerCount"] == 2 and len(soak["players"]) == 2, "Soak requires a host and client")
    require(soak["durationMinutes"] == 10 and soak["elapsedSeconds"] >= 600, "Soak did not measure ten minutes")
    require(all(p["errors"] == 0 and p["disconnects"] == 0 and p["activityCycles"] > 0 for p in soak["players"]),
            "Soak players had errors, disconnects or no activity")

    revisions = [main["revision"], staging["revision"], to_prod["targetRevision"]]
    branches = [branch_for_revision(args.workspace, args.repository, r) for r in revisions]
    require(branches == [args.main_branch, args.staging_branch, args.prod_branch],
            f"Unexpected UVCS promotion chain: {branches}")
    for source, target, branch in zip(revisions, revisions[1:], branches[1:]):
        verify_merge(args.workspace, args.repository, source, target, branch)
        verify_content(args.workspace, args.repository, source, target)
    return {"repository": args.repository, "revisions": dict(zip(branches, revisions)),
            "main": main, "staging": staging, "build": build_evidence, "load": load, "soak": soak}


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--url", required=True)
    parser.add_argument("--workspace", type=Path, required=True)
    parser.add_argument("--repository", required=True)
    parser.add_argument("--main-run", required=True)
    parser.add_argument("--staging-run", required=True)
    parser.add_argument("--main-branch", default="/main")
    parser.add_argument("--staging-branch", default="/main/staging")
    parser.add_argument("--prod-branch", default="/main/prod")
    parser.add_argument("--players", type=int, nargs="+", default=[4, 8])
    parser.add_argument("--out", type=Path, required=True)
    options = parser.parse_args()
    evidence = verify(options)
    with options.out.open("x", encoding="utf-8") as output:
        json.dump(evidence, output, indent=2, allow_nan=False)
    print("Verified Main, Staging and Prod", evidence["revisions"])
