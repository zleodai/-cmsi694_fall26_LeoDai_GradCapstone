import hashlib
import io
import json
import unittest
from pathlib import Path
from tempfile import TemporaryDirectory
from types import SimpleNamespace
from unittest.mock import Mock, call, patch

import verify_chain as chain
from verify_chain import verify, verify_run_bindings


class BindingEvidenceTests(unittest.TestCase):
    def setUp(self):
        self.repo = "Game@localhost:8084"
        self.bindings = [
            {"id": "main-editor", "repository": self.repo, "identity": "main-config"},
            {"id": "staging-editor", "repository": self.repo, "identity": "staging-config"},
        ]
        self.runs = [
            {"id": "a" * 32, "bindingId": "main-editor", "bindingIdentity": "main-config", "revision": 11},
            {"id": "b" * 32, "bindingId": "staging-editor", "bindingIdentity": "staging-config", "revision": 12},
        ]

    def test_distinct_bindings_in_one_repository(self):
        verify_run_bindings(self.repo, self.bindings, self.runs)

    def test_foreign_run_is_rejected_before_linking_revisions(self):
        self.bindings[0]["repository"] = "OtherGame@localhost:8084"
        origin = "http://localhost:5286"
        pages = {origin + "/api/pipelines": {"bindings": self.bindings}}
        pages.update({origin + "/api/pipelines/runs/" + run["id"]: run for run in self.runs})
        args = SimpleNamespace(url=origin, repository=self.repo, main_run=self.runs[0]["id"], staging_run=self.runs[1]["id"])
        with patch("verify_chain.build_opener") as opener:
            opener.return_value.open.side_effect = lambda url, timeout: io.BytesIO(json.dumps(pages[url]).encode())
            with self.assertRaisesRegex(ValueError, "another repository"):
                verify(args)

    def test_missing_or_changed_historical_binding_is_rejected(self):
        with self.assertRaisesRegex(ValueError, "no unique configured binding"):
            verify_run_bindings(self.repo, self.bindings[:1], self.runs)
        self.bindings[0]["identity"] = "reused-id"
        with self.assertRaisesRegex(ValueError, "unverifiable binding"):
            verify_run_bindings(self.repo, self.bindings, self.runs)
        del self.runs[0]["bindingIdentity"]
        del self.bindings[0]["identity"]
        with self.assertRaisesRegex(ValueError, "unverifiable binding"):
            verify_run_bindings(self.repo, self.bindings, self.runs)


class QualificationTests(unittest.TestCase):
    def setUp(self):
        self.workspace = Path(self.enterContext(TemporaryDirectory()))
        self.args = SimpleNamespace(
            url="http://localhost:5286/", workspace=self.workspace, repository="Arena@localhost:8084",
            main_run="a" * 32, staging_run="b" * 32, main_branch="/main",
            staging_branch="/main/staging", prod_branch="/main/prod", players=[4, 8],
        )
        a = self.args
        self.build_id = "c" * 32
        self.main = {
            "id": a.main_run, "branch": a.main_branch, "revision": 11, "status": "Passed",
            "steps": [
                {"id": "edit", "kind": "EditMode", "status": "Passed"},
                {"id": "play", "kind": "PlayMode", "status": "Passed"},
                {"kind": "Promote", "status": "Passed", "targetRevision": 12, "target": a.staging_branch},
            ],
        }
        self.staging = {
            "id": a.staging_run, "branch": a.staging_branch, "revision": 12, "status": "Passed",
            "steps": [
                {"id": "build", "kind": "Build", "status": "Passed", "buildId": self.build_id},
                {"kind": "Load", "status": "Passed", "reportUrl": "/Loads?id=load"},
                {"kind": "Soak", "status": "Passed", "reportUrl": "/Soaks?id=soak"},
                {"kind": "Promote", "status": "Passed", "targetRevision": 13, "target": a.prod_branch},
            ],
        }
        for run in (self.main, self.staging):
            run.update(bindingId="example", bindingIdentity="test-config")
        root = self.workspace / "Builds" / "PlaytestOps" / self.build_id
        root.mkdir(parents=True)
        artifacts = []
        for name, data in (("Player.exe", b"fixture player"), ("playtestops-streaming.json", b"{}")):
            (root / name).write_bytes(data)
            artifacts.append({"path": name, "bytes": len(data), "sha256": hashlib.sha256(data).hexdigest()})
        self.manifest = {
            "buildId": self.build_id,
            "sourceRevision": hashlib.sha256(f"{a.repository}\n{a.staging_branch}\n12".encode()).hexdigest(),
            "activeTarget": "StandaloneWindows64", "result": "Succeeded", "totalErrors": 0,
            "artifactListTruncated": False, "artifacts": artifacts, "unityVersion": "6000.6.0f1", "totalWarnings": 1,
        }
        outcome = {"buildId": self.build_id, "state": "Finished", "verdict": "Passed", "cleanupOutcome": "Released"}
        self.load = dict(outcome, stages=[
            {"target": players, "active": players, "verdict": "Passed", "measuredSeconds": 30, "errors": 0}
            for players in a.players
        ])
        self.soak = dict(outcome, playerCount=2, durationMinutes=10, elapsedSeconds=600, players=[
            {"errors": 0, "disconnects": 0, "activityCycles": 1},
            {"errors": 0, "disconnects": 0, "activityCycles": 2},
        ])
        self.results_xml = b'<test-run result="Passed"><test-case result="Passed" fullname="Arena.Test"/></test-run>'

        self.http = self.enterContext(patch.object(chain, "build_opener")).return_value
        self.http.open.side_effect = self.open_response
        self.branch = self.enterContext(patch.object(
            chain, "branch_for_revision", side_effect=[a.main_branch, a.staging_branch, a.prod_branch]))
        self.merge = self.enterContext(patch.object(chain, "verify_merge"))
        self.content = self.enterContext(patch.object(chain, "verify_content"))

    def open_response(self, url, *, timeout):
        runs = "http://localhost:5286/api/pipelines/runs/"
        main, staging = runs + self.args.main_run, runs + self.args.staging_run
        if url in [f"{main}/evidence/{step}/test-results.xml" for step in ("edit", "play")]:
            return io.BytesIO(self.results_xml)
        data = {
            "http://localhost:5286/api/pipelines": {
                "bindings": [{"id": "example", "identity": "test-config", "repository": self.args.repository}]
            },
            main: self.main, staging: self.staging,
            f"{staging}/evidence/build/build-manifest.json": self.manifest,
            "http://localhost:5286/Loads?handler=Summary&id=load": self.load,
            "http://localhost:5286/Soaks?handler=Summary&id=soak": self.soak,
        }
        return io.BytesIO(json.dumps(data[url]).encode())

    def test_qualifies_the_pinned_chain_at_the_soak_duration_boundary(self):
        result = chain.verify(self.args)

        a = self.args
        self.assertEqual(result["revisions"], {a.main_branch: 11, a.staging_branch: 12, a.prod_branch: 13})
        self.assertEqual(result["main"]["steps"][1]["verifiedTestCases"], ["Arena.Test"])
        self.assertEqual(result["build"]["id"], self.build_id)
        self.assertEqual(result["build"]["verifiedSizes"], 2)
        self.assertEqual(result["build"]["verifiedHashes"], 2)
        self.assertEqual(self.branch.call_args_list, [call(a.workspace, a.repository, rev) for rev in (11, 12, 13)])
        links = [(11, 12, a.staging_branch), (12, 13, a.prod_branch)]
        self.assertEqual(self.merge.call_args_list, [call(a.workspace, a.repository, *link) for link in links])
        self.assertEqual(self.content.call_args_list, [call(a.workspace, a.repository, *link[:2]) for link in links])

    def test_rejects_unqualified_evidence_before_inspecting_uvcs(self):
        cases = [
            (self.main["steps"][0], "status", "Skipped", "required step did not pass"),
            (self.main, "steps", list(reversed(self.main["steps"])), "Unexpected qualification steps"),
            (self.main["steps"][2], "targetRevision", 99, "did not test Main's promotion"),
            (self.manifest, "sourceRevision", "0" * 64, "another changeset"),
            (self.manifest, "artifactListTruncated", True, "Incomplete Windows build"),
            (self.manifest["artifacts"][0], "bytes", 0, "Artifact size differs"),
            (self.manifest["artifacts"][0], "sha256", "0" * 64, "Artifact hash differs"),
            (self.manifest["artifacts"][1], "sha256", None, "Missing player or test capability hashes"),
            (self.load, "stages", self.load["stages"][:1], "Unexpected load ramp"),
            (self.load["stages"][1], "active", 7, "Load stage failed"),
            (self.load["stages"][1], "errors", 1, "Load stage failed"),
            (self.soak, "cleanupOutcome", "Pending", "did not release"),
            (self.soak, "buildId", "d" * 32, "different build"),
            (self.soak, "elapsedSeconds", 599.999, "did not measure ten minutes"),
            (self.soak["players"][1], "disconnects", 1, "players had errors"),
            (self.soak["players"][1], "activityCycles", 0, "players had errors"),
        ]
        for obj, field, value, error in cases:
            with self.subTest(error=error, field=field), patch.dict(obj, {field: value}):
                with self.assertRaisesRegex(ValueError, error):
                    chain.verify(self.args)
        self.branch.assert_not_called()
        self.merge.assert_not_called()
        self.content.assert_not_called()

    def test_rejects_xml_with_no_cases_or_a_skipped_case(self):
        for cases in (b"", b'<test-case result="Passed"/><test-case result="Skipped"/>'):
            with self.subTest(cases=cases):
                self.results_xml = b'<test-run result="Passed">' + cases + b"</test-run>"
                with self.assertRaisesRegex(ValueError, "exclusively passing cases"):
                    chain.verify(self.args)
        self.branch.assert_not_called()


class UvcsEvidenceTests(unittest.TestCase):
    @patch.object(chain, "cm")
    def test_native_merge_requires_matching_type_source_destination_and_branch(self, cm):
        fields = {"TYPE": "merge", "DSTBRANCH": "br:/main/staging", "SRCCHANGESET": "11", "DSTCHANGESET": "12"}

        def merge_xml(row):
            return "<MERGES><MERGE>" + "".join(f"<{key}>{value}</{key}>" for key, value in row.items()) + "</MERGE></MERGES>"

        cm.return_value = merge_xml(fields)
        chain.verify_merge(".", "Arena", 11, 12, "/main/staging")
        for field, value in (("TYPE", "cherrypick"), ("DSTBRANCH", "br:/main/prod"),
                             ("SRCCHANGESET", "10"), ("DSTCHANGESET", "13")):
            with self.subTest(field=field):
                cm.return_value = merge_xml(dict(fields, **{field: value}))
                with self.assertRaisesRegex(ValueError, "no merge linking changesets 11 and 12"):
                    chain.verify_merge(".", "Arena", 11, 12, "/main/staging")

    def test_same_length_content_changes_are_rejected_even_when_manifests_match(self):
        def cm(_workspace, command, *args):
            if command == "ls":
                return "Assets/Player.cs\tF\n"
            if command == "diff":
                return "C|F|21|22\n"
            if command == "cat":
                path = Path(next(arg.removeprefix("--file=") for arg in args if arg.startswith("--file=")))
                path.write_bytes(contents[args[0]])
                return ""
            self.fail(f"Unexpected UVCS command: {command}")

        contents = {"revid:21@Arena": b"same", "revid:22@Arena": b"same"}
        with patch.object(chain, "cm", Mock(side_effect=cm)):
            chain.verify_content(".", "Arena", 11, 12)
            contents["revid:22@Arena"] = b"diff"
            with self.assertRaisesRegex(ValueError, "Different file contents"):
                chain.verify_content(".", "Arena", 11, 12)


if __name__ == "__main__":
    unittest.main()
