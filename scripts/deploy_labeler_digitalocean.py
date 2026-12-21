"""Select a verified labeler image digest in the labeler app's full App Platform spec.

The labeler runs as its own App Platform app. A spec PUT replaces that app's whole
configuration, so this script changes only the labeler service's image selection,
preserves everything else (including its VPC), writes once, and never prints the
secret-bearing spec.
"""

import copy
import json
import os
import re
import time
import urllib.error
import urllib.request
import uuid
from urllib.parse import urljoin, urlsplit

REPOSITORY = "maddybot-labeler"
# The operator Privacy page says the service and its database are hosted in the United
# States, so deployment fails closed unless both actually are.
US_APP_REGIONS = ("atl", "nyc", "sfo")
US_DATABASE_REGION = re.compile(r"(?:atl|nyc|sfo)[0-9]+")
HTTP_PORT = 8080
LIVENESS_PATH = "/health/labeler/live"
READINESS_PATH = "/health/labeler/ready"
TERMINAL_PHASES = ("ACTIVE", "ERROR", "CANCELED", "SUPERSEDED")
UNCERTAIN_WRITE = (
    "Labeler update request failed; the provider may have accepted it. "
    "Inspect App Platform Networking and Activity before retrying; "
    "no automatic retry or rollback was submitted."
)
VERIFICATION_FAILED = (
    "Labeler update accepted; verification failed. Inspect App Platform Networking and Activity "
    "before retrying; no automatic retry or rollback was submitted."
)


def api(token, path, body=None):
    request = urllib.request.Request(
        "https://api.digitalocean.com/v2" + path,
        data=json.dumps(body).encode() if body is not None else None,
        headers={
            "Authorization": "Bearer " + token,
            "Content-Type": "application/json",
        },
        method="PUT" if body is not None else "GET",
    )
    try:
        with urllib.request.urlopen(request, timeout=60) as response:
            return json.load(response)
    except urllib.error.HTTPError as error:
        # Response bodies can echo configuration; keep them out of Actions logs.
        raise RuntimeError(f"DigitalOcean API returned HTTP {error.code}.") from None
    except urllib.error.URLError:
        raise RuntimeError("Could not reach the DigitalOcean API.") from None


def is_nonzero_uuid(value):
    return (
        isinstance(value, str)
        and re.fullmatch(r"[0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}", value) is not None
        and uuid.UUID(value).int != 0
    )


def require_vpc(spec, context, expected=None):
    """Fail closed unless the spec carries a valid VPC, optionally identical to a fetched one."""
    vpc = spec.get("vpc") if isinstance(spec, dict) else None
    vpc_id = vpc.get("id") if isinstance(vpc, dict) else None
    if not is_nonzero_uuid(vpc_id):
        raise RuntimeError(
            f"{context}: spec.vpc must contain a valid, nonzero UUID id. "
            "Ensure the deployment token has vpc:read; no VPC will be inferred."
        )
    if expected is not None and json.dumps(vpc, sort_keys=True) != json.dumps(expected, sort_keys=True):
        raise RuntimeError(f"{context}: VPC configuration changed.")
    return vpc


def require_check(service, field, path, description):
    check = service.get(field) or {}
    if check.get("http_path") != path or check.get("port", service.get("http_port", HTTP_PORT)) != HTTP_PORT:
        raise ValueError(f"Configure labeler {description} checks at {path} on port {HTTP_PORT} before releasing.")


def require_us_app(app):
    """Fail closed unless the app's configured and actual regions are both a US App Platform region."""
    region = app["spec"].get("region")
    actual = (app.get("region") or {}).get("slug", region)
    if region not in US_APP_REGIONS or actual != region:
        raise ValueError(
            "No update submitted: the labeler app must run in a US App Platform region "
            f"({', '.join(US_APP_REGIONS)}) to match its Privacy notice."
        )


def database_cluster(spec):
    """Return the one managed database cluster attached to the labeler app."""
    clusters = [
        d.get("cluster_name") for d in spec.get("databases", [])
        if d.get("production") and d.get("cluster_name")
    ]
    if len(clusters) != 1 or not isinstance(clusters[0], str):
        raise ValueError(
            "No update submitted: attach exactly one managed database cluster to the labeler app "
            "so its region can be verified."
        )
    return clusters[0]


def require_us_database(token, cluster_name):
    """Fail closed unless the attached managed database cluster is in a US datacenter."""
    matches = []
    path = "/databases"
    visited = set()

    while path is not None:
        if path in visited:
            raise ValueError("No update submitted: the database list repeated a pagination link.")
        visited.add(path)

        response = api(token, path)
        databases = response.get("databases") if isinstance(response, dict) else None
        if not isinstance(databases, list):
            raise ValueError("No update submitted: the database list response was malformed.")
        matches.extend(
            d for d in databases if isinstance(d, dict) and d.get("name") == cluster_name
        )
        path = next_database_page(response)

    if len(matches) != 1 or not US_DATABASE_REGION.fullmatch(str(matches[0].get("region", ""))):
        raise ValueError(
            "No update submitted: the labeler's managed database cluster must be uniquely visible "
            "and in a US datacenter to match its Privacy notice. Ensure the token has database:read."
        )


def next_database_page(response):
    """Return a validated DigitalOcean database-list page path, or None when exhausted."""
    links = response.get("links", {})
    if links is None:
        links = {}
    if not isinstance(links, dict):
        raise ValueError("No update submitted: the database pagination response was malformed.")

    pages = links.get("pages", {})
    if pages is None:
        pages = {}
    if not isinstance(pages, dict):
        raise ValueError("No update submitted: the database pagination response was malformed.")

    next_url = pages.get("next")
    if next_url is None:
        return None
    if not isinstance(next_url, str) or not next_url:
        raise ValueError("No update submitted: the database pagination link was malformed.")

    try:
        parsed = urlsplit(urljoin("https://api.digitalocean.com/v2/databases", next_url))
    except ValueError:
        raise ValueError("No update submitted: the database pagination link was invalid.") from None

    if (
        parsed.scheme != "https"
        or parsed.netloc.lower() != "api.digitalocean.com"
        or parsed.path != "/v2/databases"
        or not parsed.query
        or parsed.fragment
    ):
        raise ValueError("No update submitted: the database pagination link was invalid.")

    return "/databases?" + parsed.query


def verification_read(token, path, key, description):
    """Read one post-write verification resource without exposing provider response details."""
    try:
        response = api(token, path)
        value = response.get(key) if isinstance(response, dict) else None
        if not isinstance(value, dict):
            raise ValueError("The verification response was malformed.")
        return value
    except Exception:
        raise RuntimeError(f"{VERIFICATION_FAILED} Could not read {description}.") from None


def normalized_spec(spec, service_name):
    """Normalize the provider's optional image tag beside a digest-pinned image."""
    if not isinstance(spec, dict):
        return None
    normalized = copy.deepcopy(spec)
    services = normalized.get("services")
    if not isinstance(services, list):
        return None
    matches = [
        service for service in services
        if isinstance(service, dict) and service.get("name") == service_name
    ]
    if len(matches) != 1 or not isinstance(matches[0].get("image"), dict):
        return None
    matches[0]["image"].pop("tag", None)
    return normalized


def require_expected_spec(actual, expected, service_name, description):
    """Reject accepted deployments whose returned configuration differs from the prepared spec."""
    actual_normalized = normalized_spec(actual, service_name)
    expected_normalized = normalized_spec(expected, service_name)
    if (
        actual_normalized is None
        or expected_normalized is None
        or actual_normalized != expected_normalized
    ):
        raise RuntimeError(
            f"{VERIFICATION_FAILED} The {description} does not match the prepared configuration."
        )


def updated_spec(app, service_name, registry, digest):
    """Return a copy of the app spec with only the labeler service's image selection changed."""
    vpc = require_vpc(app.get("spec"), "No update submitted")
    active = app.get("active_deployment")
    active_spec = active.get("spec") if isinstance(active, dict) else None
    active_vpc = require_vpc(active_spec, "No update submitted: active deployment")
    if uuid.UUID(vpc["id"]) != uuid.UUID(active_vpc["id"]):
        raise RuntimeError("No update submitted: the app and active deployment have different VPC IDs.")
    require_us_app(app)
    if not re.fullmatch(r"sha256:[0-9a-f]{64}", digest):
        raise ValueError("A verified SHA-256 image digest is required.")
    for field in ("pending_deployment", "in_progress_deployment"):
        deployment = app.get(field)
        if deployment and deployment.get("phase") not in TERMINAL_PHASES:
            raise RuntimeError("Another DigitalOcean deployment is already in progress.")
    spec = copy.deepcopy(app["spec"])
    services = [s for s in spec.get("services", []) if s.get("name") == service_name]
    if len(services) != 1:
        raise ValueError("The configured labeler service must match exactly one existing web service.")
    service = services[0]
    image = service.get("image", {})
    if (
        image.get("registry_type") != "DOCR"
        or image.get("repository") != REPOSITORY
        or image.get("registry") not in (None, "", registry)
    ):
        raise ValueError(f"The labeler service must already use the {REPOSITORY} image in DOCR.")
    # The labeler's key rotation and draining protocol assumes one known signing host.
    if service.get("instance_count") != 1 or service.get("autoscaling"):
        raise ValueError("The labeler must use one service instance without autoscaling.")
    if image.get("deploy_on_push", {}).get("enabled"):
        raise ValueError("Disable automatic registry push deployments first.")
    if service.get("http_port", HTTP_PORT) != HTTP_PORT:
        raise ValueError(f"Configure the labeler service HTTP port as {HTTP_PORT} before releasing.")
    require_check(service, "liveness_health_check", LIVENESS_PATH, "liveness")
    require_check(service, "health_check", READINESS_PATH, "readiness")
    image.pop("tag", None)
    image["digest"] = digest
    # Explicitly select the known registry, including accounts with multiple registries.
    image["registry"] = registry
    return spec


def write_summary(text):
    summary = os.environ.get("GITHUB_STEP_SUMMARY")
    if summary:
        with open(summary, "a", encoding="utf-8") as output:
            output.write(text)


def deploy(token, app_id, service_name, registry, digest):
    path = "/apps/" + app_id
    app = api(token, path)["app"]
    spec = updated_spec(app, service_name, registry, digest)
    require_us_database(token, database_cluster(app["spec"]))
    fetched_vpc = copy.deepcopy(app["spec"]["vpc"])
    old_image = next(s["image"] for s in app["spec"]["services"] if s["name"] == service_name)
    previous = json.dumps({
        k: old_image[k] for k in ("registry", "repository", "tag", "digest") if k in old_image
    })
    print("Previous labeler image: " + previous)
    write_summary(f"\nPrevious labeler image: `{previous}`\n")

    # This narrows the race window; DigitalOcean has no atomic conditional spec update.
    latest = api(token, path)["app"]
    updated_spec(latest, service_name, registry, digest)
    require_vpc(latest["spec"], "No update submitted", fetched_vpc)
    if json.dumps(latest["spec"], sort_keys=True) != json.dumps(app["spec"], sort_keys=True):
        raise RuntimeError("No update submitted: app configuration changed while preparing the update.")
    body = {"spec": spec, "update_all_source_versions": False}
    require_vpc(body["spec"], "No update submitted: prepared request", fetched_vpc)

    # Write once. A lost response can still have created a deployment.
    try:
        result = api(token, path, body)["app"]
        deployment_id = result["pending_deployment"]["id"]
        if not is_nonzero_uuid(deployment_id):
            raise ValueError("The update response did not contain a valid pending deployment ID.")
    except Exception:
        # Exceptions can contain response data; report uncertainty without chaining them.
        raise RuntimeError(UNCERTAIN_WRITE) from None
    require_vpc(result.get("spec"), VERIFICATION_FAILED, fetched_vpc)
    require_expected_spec(result.get("spec"), spec, service_name, "update response")
    print("Deployment ID: " + deployment_id, flush=True)

    deadline = time.monotonic() + 1200
    while time.monotonic() < deadline:
        deployment = verification_read(
            token,
            path + "/deployments/" + deployment_id,
            "deployment",
            "the deployment status.",
        )
        require_vpc(deployment.get("spec"), VERIFICATION_FAILED, fetched_vpc)
        require_expected_spec(deployment.get("spec"), spec, service_name, "deployment")
        phase = deployment.get("phase")
        if not isinstance(phase, str):
            raise RuntimeError(f"{VERIFICATION_FAILED} The deployment phase was malformed.")
        print("Deployment phase: " + phase, flush=True)
        if phase == "ACTIVE":
            current = verification_read(token, path, "app", "the current app configuration.")
            require_vpc(current.get("spec"), VERIFICATION_FAILED, fetched_vpc)
            require_expected_spec(current.get("spec"), spec, service_name, "current app configuration")
            active = current.get("active_deployment")
            if not isinstance(active, dict):
                raise RuntimeError(f"{VERIFICATION_FAILED} The active deployment was unavailable.")
            require_vpc(active.get("spec"), VERIFICATION_FAILED, fetched_vpc)
            require_expected_spec(active.get("spec"), spec, service_name, "active deployment")
            if active.get("id") != deployment_id:
                raise RuntimeError(f"{VERIFICATION_FAILED}: deployment was superseded.")
            write_summary(f"\nLabeler deployment `{deployment_id}` is ACTIVE.\n")
            return
        if phase in ("ERROR", "CANCELED", "SUPERSEDED"):
            raise RuntimeError(f"Labeler deployment {deployment_id} ended in {phase}. Inspect App Platform logs.")
        time.sleep(15)
    raise TimeoutError(
        "Labeler deployment did not become ACTIVE within 20 minutes. Inspect App Platform; it may still be running."
    )


if __name__ == "__main__":
    deploy(
        os.environ["DIGITALOCEAN_ACCESS_TOKEN"],
        os.environ["APP_ID"],
        os.environ["SERVICE_NAME"],
        os.environ["REGISTRY"],
        os.environ["IMAGE_DIGEST"],
    )
