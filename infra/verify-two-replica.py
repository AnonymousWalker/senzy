#!/usr/bin/env python3
import json
import os
import subprocess
import time
from concurrent.futures import ThreadPoolExecutor
from http.client import HTTPConnection
from http.cookies import SimpleCookie
from pathlib import Path
from threading import Barrier
from uuid import uuid4


AUTH_LIMIT = 12
TELEMETRY_LIMIT = 60
AMOUNT_MINOR = 1_234


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


class UnexpectedStatus(RuntimeError):
    def __init__(self, replica, method, path, expected, actual):
        super().__init__(f"API {replica}: {method} {path} expected {expected}, got {actual}")
        self.actual = actual


class Edge:
    def __init__(self, port):
        self.port = port
        self.auth_requests = 0
        self.origin = f"http://127.0.0.1:{port}"

    def request(self, replica, method, path, *, status=200, body=None, headers=None, code=None):
        request_headers = {"X-Senzy-Test-Replica": replica, "Origin": self.origin}
        request_headers.update(headers or {})
        payload = None
        if body is not None:
            request_headers["Content-Type"] = "application/json"
            payload = json.dumps(body)

        connection = HTTPConnection("127.0.0.1", self.port, timeout=15)
        try:
            connection.request(method, path, payload, request_headers)
            response = connection.getresponse()
            response_body = response.read()
            require(response.getheader("X-Senzy-Test-Replica") == replica, f"Expected edge route {replica}")
            if response.status != status:
                raise UnexpectedStatus(replica, method, path, status, response.status)
            if path.startswith("/v1/auth/") and 200 <= status < 300:
                self.auth_requests += 1
            value = json.loads(response_body) if response_body else None
            if code is not None:
                require(value.get("code") == code and value.get("traceId"), f"Expected Problem Details {code}")
            return value, response.headers
        finally:
            connection.close()


def wait_for_available(request):
    deadline = time.monotonic() + 15
    while True:
        try:
            return request()
        except (OSError, UnexpectedStatus) as error:
            if isinstance(error, UnexpectedStatus) and error.actual not in (502, 503):
                raise
            if time.monotonic() >= deadline:
                raise
            time.sleep(0.2)


def check_ready(edge):
    upstreams = set()
    for replica in ("a", "b"):
        response, headers = wait_for_available(lambda: edge.request(replica, "GET", "/health/ready"))
        require(response["status"] == "ready", f"API {replica} did not report readiness")
        upstreams.add(headers.get("X-Senzy-Test-Upstream"))
    require(None not in upstreams and len(upstreams) == 2, "The edge did not reach two distinct upstreams")


def cookies_from(headers, cookies):
    for cookie in headers.get_all("Set-Cookie", []):
        cookies.load(cookie)
    return {"Cookie": "; ".join(f"{name}={morsel.value}" for name, morsel in cookies.items())}


def csrf_cookie_is_secure(response_headers):
    cookies = SimpleCookie()
    for line in response_headers.splitlines():
        name, _, value = line.strip().partition(":")
        if name.lower() == "set-cookie":
            cookies.load(value.strip())
    require("senzy.csrf" in cookies, "Expected a CSRF cookie in the response")
    return bool(cookies["senzy.csrf"]["secure"])


def check_replica_flows(edge):
    checks_started = time.monotonic()
    for replica in ("a", "b"):
        config, _ = edge.request(replica, "GET", "/v1/config")
        require(config["sandboxBankingEnabled"] is False, f"API {replica} advertised sandbox banking")
        edge.request(replica, "GET", "/v1/banking/institutions", status=404)

    password = f"Replica{uuid4().hex}"
    for replica, handle in (("a", "replicaalice"), ("b", "replicabob")):
        edge.request(replica, "POST", "/v1/auth/register", status=201, body={
            "email": f"{handle}@example.test", "password": password,
            "displayName": handle, "handle": handle,
        })

    cookies = SimpleCookie()
    anonymous_csrf, headers = edge.request("a", "GET", "/v1/auth/csrf")
    anonymous = cookies_from(headers, cookies)
    anonymous["X-CSRF-TOKEN"] = anonymous_csrf["token"]
    _, headers = edge.request("b", "POST", "/v1/auth/login?useCookies=true", headers=anonymous, body={
        "email": "replicaalice@example.test", "password": password,
    })
    browser = cookies_from(headers, cookies)
    require("senzy.session" in cookies, "Cookie login did not issue an application session")
    profile, _ = edge.request("a", "GET", "/v1/profile/", headers=browser)
    require(profile["handle"] == "replicaalice", "API a did not accept API b's cookie")

    authenticated_csrf, headers = edge.request("a", "GET", "/v1/auth/csrf", headers=browser)
    browser = cookies_from(headers, cookies)
    alice = browser | {"X-CSRF-TOKEN": authenticated_csrf["token"]}

    tokens, _ = edge.request("a", "POST", "/v1/auth/login", body={
        "email": "replicabob@example.test", "password": password,
    })
    bob = {"Authorization": f"Bearer {tokens['accessToken']}"}
    profile, _ = edge.request("b", "GET", "/v1/profile/", headers=bob)
    require(profile["handle"] == "replicabob", "API b did not accept API a's bearer token")

    for replica in ("a", "b"):
        edge.request(replica, "GET", "/v1/funding-transfers/", status=404, headers=bob)

    sender_wallet, _ = edge.request("a", "GET", "/v1/wallet/", headers=alice)
    receiver_wallet, _ = edge.request("b", "GET", "/v1/wallet/", headers=bob)
    idempotent = alice | {"Idempotency-Key": str(uuid4())}
    payment = {"recipientHandle": "replicabob", "amountMinor": AMOUNT_MINOR, "currency": "USD", "note": "Replica check"}
    edge.request("b", "POST", "/v1/payments/", status=400, code="csrf_invalid", body=payment, headers=browser)

    start = Barrier(2, timeout=5)

    def pay(replica):
        start.wait()
        result, _ = edge.request(replica, "POST", "/v1/payments/", status=201, body=payment, headers=idempotent)
        return result["id"]

    with ThreadPoolExecutor(max_workers=2) as pool:
        payment_a, payment_b = pool.map(pay, ("a", "b"))
    require(payment_a == payment_b, "Concurrent replay returned two payment IDs")

    for replica in ("a", "b"):
        rows, _ = edge.request(replica, "GET", "/v1/payments/", headers=alice)
        require([item["id"] for item in rows["items"]] == [payment_a], f"API {replica} did not show exactly one payment")
    sender_after, _ = edge.request("b", "GET", "/v1/wallet/", headers=alice)
    receiver_after, _ = edge.request("a", "GET", "/v1/wallet/", headers=bob)
    require(sender_after["availableMinor"] == sender_wallet["availableMinor"] - AMOUNT_MINOR, "Sender balance was not debited once")
    require(receiver_after["availableMinor"] == receiver_wallet["availableMinor"] + AMOUNT_MINOR, "Receiver balance was not credited once")

    for replica in ("a", "b"):
        edge.request(replica, "GET", "/v1/payments/", status=429, code="rate_limited", headers=alice)
    edge.request("b", "GET", "/v1/payments/", headers=bob)
    print("Cross-replica payment replay, balances, and actor rate limit passed", flush=True)

    edge.request("b", "POST", "/v1/auth/logout", status=204, headers=alice, body={})
    edge.request("a", "GET", "/v1/profile/", status=401, code="invalid_session", headers=browser)
    print("Cookie login, CSRF, logout revocation, bearer token, and disabled sandbox banking passed", flush=True)

    for count in range(edge.auth_requests, AUTH_LIMIT + 2):
        exhausted = count >= AUTH_LIMIT
        edge.request(
            "a" if count % 2 == 0 else "b", "GET", "/v1/auth/csrf",
            status=429 if exhausted else 200, code="rate_limited" if exhausted else None,
            headers={"X-Forwarded-For": f"198.51.100.{count}", "Forwarded": f"for=203.0.113.{count}"},
        )
    require(time.monotonic() - checks_started < 60, "Auth quota check crossed its full time window")
    print("Shared auth limit held across the edge with changing forwarded input", flush=True)
    return bob


def check_telemetry_limit(edge, bob):
    event = {"event": "activity_viewed", "screen": "activity"}
    started = time.monotonic()
    for index in range(TELEMETRY_LIMIT):
        replica = ("a", "b")[index % 2]
        edge.request(replica, "POST", "/v1/telemetry", status=202, body=event, headers=bob)
    for replica in ("a", "b"):
        edge.request(replica, "POST", "/v1/telemetry", status=429, code="rate_limited", body=event, headers=bob)
    require(time.monotonic() - started < 60, "Telemetry quota check crossed its full time window")
    print("One telemetry budget limited the same actor across both replicas", flush=True)


def check_trusted_proxy(compose):
    result = compose(
        "exec", "-T", "edge", "wget", "-S", "-O", "/dev/null",
        "http://127.0.0.1:8081/v1/auth/csrf", capture=True,
    )
    require(csrf_cookie_is_secure(result.stderr), "Trusted HTTPS forwarding did not set a Secure cookie")
    print("Nginx forwarded a second client IP and an HTTPS scheme the API trusted", flush=True)


def check_untrusted_peer(compose):
    for index in range(AUTH_LIMIT + 1):
        response_headers = ("--dump-header", "-") if index == 0 else ()
        result = compose(
            "exec", "-T", "api-a", "curl", "--silent", "--show-error", "--max-time", "10",
            "--output", "/dev/null", "--write-out", "%{http_code}",
            "--header", f"X-Forwarded-For: 198.51.100.{index + 1}",
            "--header", "X-Forwarded-Proto: https", *response_headers,
            "http://api-b:8080/v1/auth/csrf", capture=True,
        )
        expected = "429" if index == AUTH_LIMIT else "200"
        actual = result.stdout.splitlines()[-1]
        require(actual == expected, f"Untrusted peer auth request expected {expected}, got {actual}")
        if index == 0:
            require(not csrf_cookie_is_secure(result.stdout), "Untrusted HTTPS header set a Secure cookie")
    print("The API ignored forwarded IP and scheme from an untrusted peer", flush=True)


def check_redis_recovery(compose, edge, bob):
    compose("stop", "redis")
    for replica in ("a", "b"):
        edge.request(replica, "GET", "/health/ready", status=503, code="service_unavailable")
        edge.request(replica, "GET", "/v1/payments/", status=503, code="service_unavailable", headers=bob)
    compose("up", "--detach", "--wait", "--wait-timeout", "30", "redis")
    check_ready(edge)
    for replica in ("a", "b"):
        wait_for_available(lambda: edge.request(replica, "GET", "/v1/payments/", headers=bob))
    print("Both replicas failed closed during a Redis outage and recovered after restart", flush=True)


def check_redis_write_denial(compose, edge, bob):
    def redis(*args):
        return compose("exec", "-T", "redis", "redis-cli", "-e", *args, capture=True).stdout.strip()

    _, maxmemory = redis("CONFIG", "GET", "maxmemory").splitlines()
    require(redis("CONFIG", "GET", "maxmemory-policy").splitlines()[-1] == "noeviction",
            "Write-denial test requires Redis noeviction")
    require(redis("CONFIG", "SET", "maxmemory", "1") == "OK", "Could not set Redis maxmemory")
    try:
        require(redis("PING") == "PONG", "Redis was unreachable during the write-denial test")
        for replica in ("a", "b"):
            edge.request(replica, "GET", "/health")
            edge.request(replica, "GET", "/v1/payments/", status=503, code="service_unavailable", headers=bob)
            edge.request(replica, "GET", "/health/ready", status=503, code="service_unavailable")
    finally:
        require(redis("CONFIG", "SET", "maxmemory", maxmemory) == "OK", "Could not restore Redis maxmemory")
    check_ready(edge)
    print("Both replicas reported unready while Redis answered PING but refused quota writes", flush=True)


def main():
    infra = Path(__file__).resolve().parent
    project = f"senzy-replica-check-{uuid4().hex[:10]}"
    edge = Edge(int(os.environ.get("SENZY_REPLICA_PORT", "4401")))

    def compose(*args, capture=False, check=True):
        return subprocess.run(
            ["docker", "compose", "--file", str(infra / "compose.two-replica.yaml"), "--project-name", project, *args],
            check=check, capture_output=capture, text=True,
        )

    compose("build", "api-a")
    try:
        compose("up", "--detach", "--no-build", "--wait", "--wait-timeout", "90")
        check_ready(edge)
        bob = check_replica_flows(edge)
        check_telemetry_limit(edge, bob)
        check_trusted_proxy(compose)
        check_untrusted_peer(compose)
        check_redis_recovery(compose, edge, bob)
        check_redis_write_denial(compose, edge, bob)
    except Exception:
        compose("ps", "--all", check=False)
        compose("logs", "--tail", "25", "migrate", "api-a", "api-b", "edge", check=False)
        raise
    finally:
        compose("down", "--volumes", check=False)


if __name__ == "__main__":
    main()
