import io
import json
import unittest
from types import SimpleNamespace
from unittest.mock import patch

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


if __name__ == "__main__":
    unittest.main()
