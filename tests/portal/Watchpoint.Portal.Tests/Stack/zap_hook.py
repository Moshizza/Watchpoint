"""Shows ZAP the addresses of the portal, which has no pages with links yet, as a person who is signed in."""
import os

PATHS = [
    "", "health/live", "health/ready", "api/v1/session", "api/v1/session/staff", "api/v1/time", "api/v1/requests", "api/v1/licences",
    "api/v1/installations", "api/v1/flags", "api/v1/orders", "api/v1/organisations", "api/v1/users?staff=true", "api/v1/products", "api/v1/audit",
    "api/v1/requests/00000000-0000-0000-0000-000000000000", "api/v1/nothing",
]


def zap_started(zap, target):
    zap.replacer.add_rule("session", True, "REQ_HEADER", False, "Cookie", os.environ["PORTAL_COOKIE"])
    for path in PATHS:
        zap.core.access_url(target.rstrip("/") + "/" + path, True)
