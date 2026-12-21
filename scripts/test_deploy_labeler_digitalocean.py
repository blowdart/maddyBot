"""Offline labeler release checks: no database, DigitalOcean, or Bluesky access."""

import copy
import http.client
import traceback
import unittest
from unittest.mock import patch

import deploy_labeler_digitalocean as release


DIGEST = "sha256:" + "b" * 64
VPC_ID = "1a4bd827-491b-4c42-b5a9-6d45c91ffb13"
OTHER_VPC_ID = "6ec5ca5d-ac87-48b4-9ae6-4775c0eb7993"
DEPLOYMENT_ID = "3aa4d20e-5527-4c00-b496-601fbd22520a"
REGISTRY = "idunno-registry"
DATABASES = {"databases": [{"name": "maddybot-db", "region": "nyc3"}]}


def app():
    return {
        "spec": {
            "name": "maddybot-labeler",
            "region": "nyc",
            "vpc": {"id": VPC_ID},
            "databases": [{"name": "existing-database", "cluster_name": "maddybot-db", "production": True}],
            "envs": [{"key": "secret", "value": "encrypted-value"}],
            "domains": [{"domain": "labeller.example", "type": "PRIMARY"}],
            "ingress": {"rules": [{"component": {"name": "labeler"}, "match": {"path": {"prefix": "/"}}}]},
            "services": [{
                "name": "labeler",
                "instance_count": 1,
                "http_port": 8080,
                "image": {"registry_type": "DOCR", "repository": "maddybot-labeler", "tag": "old"},
                "envs": [{"key": "Labeler__ConnectionString", "value": "encrypted-value", "type": "SECRET"}],
                "health_check": {"http_path": "/health/labeler/ready", "port": 8080},
                "liveness_health_check": {"http_path": "/health/labeler/live", "port": 8080},
                "termination": {"drain_seconds": 60, "grace_period_seconds": 90},
            }],
        },
        "active_deployment": {"spec": {"vpc": {"id": VPC_ID}}},
    }


def accepted(spec):
    return {"app": {"spec": copy.deepcopy(spec), "pending_deployment": {"id": DEPLOYMENT_ID}}}


def active_responses(spec):
    return [
        {"app": app()},
        DATABASES,
        {"app": app()},
        accepted(spec),
        {"deployment": {"phase": "ACTIVE", "spec": copy.deepcopy(spec)}},
        {"app": {"spec": copy.deepcopy(spec), "active_deployment": {"id": DEPLOYMENT_ID, "spec": copy.deepcopy(spec)}}},
    ]


def invalid_vpcs():
    return (
        None, {}, "", [VPC_ID], VPC_ID,
        {"id": None}, {"id": ""}, {"id": 1},
        {"id": "existing-vpc"}, {"id": "00000000-0000-0000-0000-000000000000"},
        {"id": " " + VPC_ID}, {"id": VPC_ID[:-1]},
    )


def deploy():
    release.deploy("not-a-token", "app-id", "labeler", REGISTRY, DIGEST)


@patch.dict(release.os.environ, {"GITHUB_STEP_SUMMARY": ""})
class LabelerReleaseTests(unittest.TestCase):
    def assert_update_count(self, api, expected):
        self.assertEqual(expected, sum(len(call.args) == 3 for call in api.call_args_list))

    def test_changes_only_image_selection(self):
        original = app()
        saved = copy.deepcopy(original)
        actual = release.updated_spec(original, "labeler", REGISTRY, DIGEST)
        expected = copy.deepcopy(original["spec"])
        expected["services"][0]["image"] = {
            "registry_type": "DOCR", "repository": "maddybot-labeler",
            "registry": REGISTRY, "digest": DIGEST,
        }
        self.assertEqual(expected, actual)
        self.assertEqual(saved, original)

    @patch.object(release, "api")
    def test_invalid_or_missing_vpc_never_sends_update(self, api):
        for fetch in (0, 1):
            for missing, vpc in [(True, None)] + [(False, v) for v in invalid_vpcs()]:
                with self.subTest(fetch=fetch, missing=missing, vpc=vpc):
                    target = app()
                    if missing:
                        target["spec"].pop("vpc")
                    else:
                        target["spec"]["vpc"] = vpc
                    api.reset_mock()
                    api.side_effect = ([{"app": app()}, DATABASES] if fetch else []) + [{"app": target}]
                    with self.assertRaisesRegex(RuntimeError, "No update submitted.*spec.vpc"):
                        deploy()
                    self.assert_update_count(api, 0)

    @patch.object(release, "api")
    def test_active_deployment_vpc_must_match_on_both_fetches(self, api):
        for fetch in (0, 1):
            for active in (None, {}, "malformed", {"spec": {"vpc": {"id": OTHER_VPC_ID}}}):
                with self.subTest(fetch=fetch, active=active):
                    target = app()
                    if active is None:
                        target.pop("active_deployment")
                    else:
                        target["active_deployment"] = active
                    api.reset_mock()
                    api.side_effect = ([{"app": app()}, DATABASES] if fetch else []) + [{"app": target}]
                    with self.assertRaisesRegex(RuntimeError, r"No update submitted:.*active deployment"):
                        deploy()
                    self.assert_update_count(api, 0)

    @patch.object(release, "api")
    def test_configuration_change_during_recheck_never_sends_update(self, api):
        for change in (
            lambda a: a["spec"]["vpc"].update(id=OTHER_VPC_ID),
            lambda a: a["spec"]["vpc"].update(extra={"preserve": True}),
            lambda a: a["spec"]["envs"][0].update(value="changed"),
            lambda a: a["spec"]["services"][0]["image"].update(tag="changed"),
            lambda a: a.update(pending_deployment={"phase": "DEPLOYING"}),
        ):
            with self.subTest(change=change):
                target = app()
                change(target)
                api.reset_mock()
                api.side_effect = [{"app": app()}, DATABASES, {"app": target}]
                with self.assertRaises(RuntimeError):
                    deploy()
                self.assert_update_count(api, 0)

    @patch.object(release, "api")
    def test_different_vpcs_and_additional_fields_survive_deployment(self, api):
        for vpc_id in (VPC_ID, OTHER_VPC_ID, OTHER_VPC_ID.upper()):
            with self.subTest(vpc_id=vpc_id):
                target = app()
                target["spec"]["vpc"] = {"id": vpc_id, "extra": {"items": [1, "keep"], "enabled": True}}
                target["active_deployment"]["spec"]["vpc"]["id"] = vpc_id.lower()
                saved = copy.deepcopy(target)
                spec = release.updated_spec(target, "labeler", REGISTRY, DIGEST)
                responses = active_responses(spec)
                responses[0] = {"app": target}
                responses[2] = {"app": copy.deepcopy(target)}
                api.reset_mock()
                api.side_effect = responses
                deploy()
                body = api.call_args_list[3].args[2]
                self.assertEqual(saved["spec"]["vpc"], body["spec"]["vpc"])
                self.assertEqual({"spec": spec, "update_all_source_versions": False}, body)
                self.assert_update_count(api, 1)

    @patch.object(release, "api")
    def test_post_write_vpc_failure_never_retries_or_rolls_back(self, api):
        spec = release.updated_spec(app(), "labeler", REGISTRY, DIGEST)
        for location in ("response", "deployment", "current", "active"):
            for vpc in (None, {"id": OTHER_VPC_ID}, {"id": VPC_ID, "extra": True}):
                with self.subTest(location=location, vpc=vpc):
                    responses = active_responses(spec)
                    target = {
                        "response": responses[3]["app"]["spec"],
                        "deployment": responses[4]["deployment"]["spec"],
                        "current": responses[5]["app"]["spec"],
                        "active": responses[5]["app"]["active_deployment"]["spec"],
                    }[location]
                    target["vpc"] = vpc
                    api.reset_mock()
                    api.side_effect = responses
                    with self.assertRaisesRegex(RuntimeError, "accepted; verification failed"):
                        deploy()
                    self.assert_update_count(api, 1)

    @patch.object(release, "api")
    def test_post_write_configuration_mismatch_is_not_success(self, api):
        changes = (
            lambda spec: spec["databases"][0].update(cluster_name="different-database"),
            lambda spec: spec["envs"][0].update(value="changed"),
            lambda spec: spec["ingress"]["rules"][0]["match"]["path"].update(prefix="/changed"),
        )
        locations = {
            "response": lambda responses: responses[3]["app"]["spec"],
            "deployment": lambda responses: responses[4]["deployment"]["spec"],
            "current": lambda responses: responses[5]["app"]["spec"],
            "active": lambda responses: responses[5]["app"]["active_deployment"]["spec"],
        }
        spec = release.updated_spec(app(), "labeler", REGISTRY, DIGEST)
        for location, get_spec in locations.items():
            for change in changes:
                with self.subTest(location=location, change=change):
                    responses = active_responses(spec)
                    change(get_spec(responses))
                    api.reset_mock()
                    api.side_effect = responses
                    with self.assertRaisesRegex(RuntimeError, "accepted; verification failed"):
                        deploy()
                    self.assert_update_count(api, 1)

    @patch.object(release, "api")
    def test_provider_returned_image_tag_does_not_change_digest_verification(self, api):
        spec = release.updated_spec(app(), "labeler", REGISTRY, DIGEST)
        responses = active_responses(spec)
        returned_specs = (
            responses[3]["app"]["spec"],
            responses[4]["deployment"]["spec"],
            responses[5]["app"]["spec"],
            responses[5]["app"]["active_deployment"]["spec"],
        )
        for returned_spec in returned_specs:
            returned_spec["services"][0]["image"]["tag"] = "provider-normalized-tag"

        api.side_effect = responses
        deploy()
        self.assert_update_count(api, 1)

    def test_rejects_unsafe_targets(self):
        for change in (
            lambda a: a["spec"]["services"][0].update(instance_count=2),
            lambda a: a["spec"]["services"][0].update(autoscaling={"min_instance_count": 1}),
            lambda a: a["spec"]["services"][0].update(name="wrong"),
            lambda a: a["spec"]["services"].append(copy.deepcopy(a["spec"]["services"][0])),
            lambda a: a["spec"]["services"][0].update(http_port=80),
            lambda a: a["spec"]["services"][0]["image"].update(repository="maddybot"),
            lambda a: a["spec"]["services"][0]["image"].update(registry="other"),
            lambda a: a["spec"]["services"][0]["image"].update(deploy_on_push={"enabled": True}),
            lambda a: a["spec"]["services"][0].pop("liveness_health_check"),
            lambda a: a["spec"]["services"][0]["liveness_health_check"].update(http_path="/health/labeler/ready"),
            lambda a: a["spec"]["services"][0].pop("health_check"),
            lambda a: a["spec"]["services"][0]["health_check"].update(http_path="/health/labeler/live"),
            lambda a: a["spec"]["services"][0]["health_check"].update(port=80),
        ):
            with self.subTest(change=change):
                target = app()
                change(target)
                with self.assertRaises(ValueError):
                    release.updated_spec(target, "labeler", REGISTRY, DIGEST)

    def test_rejects_non_us_or_unverified_app_region(self):
        for change in (
            lambda a: a["spec"].pop("region"),
            lambda a: a["spec"].update(region="ams"),
            lambda a: a["spec"].update(region="tor"),
            lambda a: a.update(region={"slug": "fra"}),
        ):
            with self.subTest(change=change):
                target = app()
                change(target)
                with self.assertRaisesRegex(ValueError, "US App Platform region"):
                    release.updated_spec(target, "labeler", REGISTRY, DIGEST)

    @patch.object(release, "api")
    def test_non_us_or_unverified_database_never_sends_update(self, api):
        cases = [
            (None, {"databases": [{"name": "maddybot-db", "region": "fra1"}]}),
            (None, {"databases": [{"name": "maddybot-db", "region": "tor1"}]}),
            (None, {"databases": [{"name": "other-db", "region": "nyc3"}]}),
            (None, {"databases": [{"name": "maddybot-db", "region": "nyc3"}] * 2}),
            (None, {}),
            (lambda a: a["spec"].update(databases=[]), DATABASES),
            (lambda a: a["spec"]["databases"][0].pop("production"), DATABASES),
        ]
        for change, databases in cases:
            with self.subTest(databases=databases):
                target = app()
                if change:
                    change(target)
                api.reset_mock()
                api.side_effect = [{"app": target}, databases]
                with self.assertRaisesRegex(ValueError, "No update submitted"):
                    deploy()
                self.assert_update_count(api, 0)

    @patch.object(release, "api")
    def test_follows_database_pages_before_checking_cluster_visibility(self, api):
        spec = release.updated_spec(app(), "labeler", REGISTRY, DIGEST)
        responses = active_responses(spec)
        responses[1] = {
            "databases": [{"name": "other-db", "region": "fra1"}],
            "links": {"pages": {"next": "https://api.digitalocean.com/v2/databases?page=2"}},
        }
        responses.insert(2, {"databases": [{"name": "maddybot-db", "region": "nyc3"}]})
        api.side_effect = responses

        deploy()

        database_paths = [
            call.args[1] for call in api.call_args_list if call.args[1].startswith("/databases")
        ]
        self.assertEqual(["/databases", "/databases?page=2"], database_paths)
        self.assert_update_count(api, 1)

    @patch.object(release, "api")
    def test_invalid_or_repeated_database_page_never_sends_update(self, api):
        cases = (
            [
                {
                    "databases": [],
                    "links": {"pages": {"next": "https://example.test/v2/databases?page=2"}},
                }
            ],
            [
                {
                    "databases": [],
                    "links": {"pages": {"next": "https://api.digitalocean.com/v2/databases?page=2"}},
                },
                {
                    "databases": [],
                    "links": {"pages": {"next": "https://api.digitalocean.com/v2/databases?page=2"}},
                },
            ],
        )
        for pages in cases:
            with self.subTest(pages=pages):
                api.reset_mock()
                api.side_effect = [{"app": app()}] + pages
                with self.assertRaisesRegex(ValueError, "pagination"):
                    deploy()
                self.assert_update_count(api, 0)

    def test_rejects_invalid_digest(self):
        for digest in ("latest", "sha256:" + "B" * 64, "sha256:" + "b" * 63):
            with self.subTest(digest=digest), self.assertRaises(ValueError):
                release.updated_spec(app(), "labeler", REGISTRY, digest)

    @patch.object(release, "api")
    def test_lost_or_malformed_update_response_is_not_retried(self, api):
        for outcome in (
            RuntimeError("Lost response"),
            {"unexpected": True},
            {"app": None},
            {"app": []},
            {"app": {}},
            {"app": {"pending_deployment": None}},
            {"app": {"pending_deployment": "malformed"}},
            {"app": {"pending_deployment": {"id": 123}}},
            {"app": {"pending_deployment": {"id": "secret-response-fragment"}}},
        ):
            with self.subTest(outcome=outcome):
                api.reset_mock()
                api.side_effect = [{"app": app()}, DATABASES, {"app": app()}, outcome]
                with self.assertRaisesRegex(RuntimeError, "provider may have accepted it") as caught:
                    deploy()
                self.assertEqual(4, api.call_count)
                self.assert_update_count(api, 1)
                self.assertNotIn(
                    "secret-response-fragment",
                    "".join(traceback.format_exception(caught.exception)),
                )

    @patch.object(release, "api")
    def test_post_write_read_failures_report_accepted_update_guidance(self, api):
        spec = release.updated_spec(app(), "labeler", REGISTRY, DIGEST)
        for index in (4, 5):
            for outcome in (RuntimeError("secret-response-fragment"), {}):
                with self.subTest(index=index, outcome=type(outcome).__name__):
                    responses = active_responses(spec)
                    responses[index] = outcome
                    api.reset_mock()
                    api.side_effect = responses
                    with self.assertRaisesRegex(RuntimeError, "update accepted; verification failed") as caught:
                        deploy()
                    self.assertIn("Networking and Activity", str(caught.exception))
                    self.assertNotIn(
                        "secret-response-fragment",
                        "".join(traceback.format_exception(caught.exception)),
                    )
                    self.assert_update_count(api, 1)

    @patch.object(release.urllib.request, "urlopen")
    def test_response_read_failures_hide_response_content(self, urlopen):
        real_api = release.api
        for error in (
            http.client.IncompleteRead(b"secret-response-fragment", 100),
            ConnectionResetError("secret-response-fragment"),
        ):
            with self.subTest(error=type(error).__name__):
                urlopen.reset_mock()
                urlopen.return_value.__enter__.return_value.read.side_effect = error

                def request(token, path, body=None):
                    if body is None:
                        return DATABASES if path == "/databases" else {"app": app()}
                    return real_api(token, path, body)

                with patch.object(release, "api", side_effect=request) as api:
                    with self.assertRaisesRegex(RuntimeError, "provider may have accepted it") as caught:
                        deploy()
                    self.assert_update_count(api, 1)
                urlopen.assert_called_once()
                self.assertEqual("PUT", urlopen.call_args.args[0].get_method())
                self.assertNotIn(
                    "secret-response-fragment",
                    "".join(traceback.format_exception(caught.exception)),
                )

    @patch.object(release, "api")
    def test_superseded_failed_or_wrong_image_is_not_success(self, api):
        stale = app()["spec"]
        for responses in (
            [accepted(stale), {"deployment": {"phase": "ERROR", "spec": stale}}],
            [accepted(stale), {"deployment": {"phase": "ACTIVE", "spec": stale}},
             {"app": {"spec": stale, "active_deployment": {"id": "different", "spec": stale}}}],
            [accepted(stale), {"deployment": {"phase": "ACTIVE", "spec": stale}},
             {"app": {"spec": stale, "active_deployment": {"id": DEPLOYMENT_ID, "spec": stale}}}],
        ):
            with self.subTest(responses=len(responses)):
                api.reset_mock()
                api.side_effect = [{"app": app()}, DATABASES, {"app": app()}] + responses
                with self.assertRaises(RuntimeError):
                    deploy()
                self.assert_update_count(api, 1)

    @patch.object(release, "api")
    def test_waits_for_exact_active_deployment(self, api):
        spec = release.updated_spec(app(), "labeler", REGISTRY, DIGEST)
        api.side_effect = active_responses(spec)
        deploy()
        self.assert_update_count(api, 1)

    @patch.object(release.time, "sleep")
    @patch.object(release.time, "monotonic", side_effect=[0, 0, 1201])
    @patch.object(release, "api")
    def test_timeout_is_failure_without_second_update(self, api, monotonic, sleep):
        spec = release.updated_spec(app(), "labeler", REGISTRY, DIGEST)
        api.side_effect = [
            {"app": app()},
            DATABASES,
            {"app": app()},
            accepted(spec),
            {"deployment": {"phase": "DEPLOYING", "spec": spec}},
        ]
        with self.assertRaises(TimeoutError):
            deploy()
        self.assert_update_count(api, 1)


if __name__ == "__main__":
    unittest.main()
