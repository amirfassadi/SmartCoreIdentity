import os
import socket


def _offset():
    value = os.environ.get("SMARTCORE_E2E_PORT_OFFSET", "0")
    if not value.isdecimal():
        raise ValueError("SMARTCORE_E2E_PORT_OFFSET must be a non-negative integer.")
    result = int(value)
    if result > 50000:
        raise ValueError("SMARTCORE_E2E_PORT_OFFSET must not exceed 50000.")
    return result


def _port(name, default):
    value = os.environ.get(name, str(default))
    if not value.isdecimal():
        raise ValueError(f"{name} must be a TCP port.")
    result = int(value)
    if not 1024 <= result <= 65535:
        raise ValueError(f"{name} must be between 1024 and 65535.")
    return result


def _ports(name, defaults):
    values = os.environ.get(name)
    result = tuple(int(value) for value in values.split(",")) if values else defaults
    if len(result) != 2 or len(set(result)) != 2 or any(not 1024 <= value <= 65535 for value in result):
        raise ValueError(f"{name} must contain two distinct TCP ports.")
    if any(value + 100 > 65535 for value in result):
        raise ValueError(f"{name} leaves no valid HTTPS companion port.")
    return result


def identity_port():
    return _port("SMARTCORE_IDENTITY_E2E_PORT", 5157 + _offset())


def business_port():
    return _port("SMARTCORE_BUSINESS_E2E_PORT", 5280 + _offset())


def growth_port():
    return _port("SMARTCORE_GROWTH_E2E_PORT", 5188 + _offset())


def araz_bff_ports():
    offset = _offset()
    return _ports("SMARTCORE_BFF_E2E_PORTS", (5271 + offset, 5272 + offset))


def araz_bff_ports():
    offset = _offset()
    return _ports("SMARTCORE_BFF_E2E_PORTS", (5271 + offset, 5272 + offset))


def faghih_bff_ports():
    offset = _offset()
    return _ports("SMARTCORE_FAGHIH_BFF_E2E_PORTS", (5281 + offset, 5282 + offset))


def araz_ingress_port():
    return _port("SMARTCORE_ARAZ_INGRESS_E2E_PORT", 7443 + _offset())


def faghih_ingress_port():
    return _port("SMARTCORE_FAGHIH_INGRESS_E2E_PORT", 7444 + _offset())


def faghih_frontend_port():
    return _port("SMARTCORE_FAGHIH_FRONTEND_E2E_PORT", 4173 + _offset())


def identity_web_port():
    return _port("SMARTCORE_IDENTITY_WEB_E2E_PORT", 3181 + _offset())


def araz_host():
    value = os.environ.get("SMARTCORE_ARAZ_E2E_HOST", "localhost")
    if value not in {"localhost", "127.0.0.1", "127.0.0.2"}:
        raise ValueError("SMARTCORE_ARAZ_E2E_HOST must be a loopback host.")
    return value


def faghih_host():
    value = os.environ.get("SMARTCORE_FAGHIH_E2E_HOST", "127.0.0.2")
    if value not in {"localhost", "127.0.0.1", "127.0.0.2"}:
        raise ValueError("SMARTCORE_FAGHIH_E2E_HOST must be a loopback host.")
    if value == araz_host():
        raise ValueError("Araz and Faghih browser hosts must differ to isolate host-only sessions.")
    return value


def loopback_bind_host(host):
    return "127.0.0.1" if host == "localhost" else host


def araz_origin():
    return f"https://{araz_host()}:{araz_ingress_port()}"


def faghih_origin():
    return f"https://{faghih_host()}:{faghih_ingress_port()}"


def identity_origin():
    return f"http://127.0.0.1:{identity_port()}"


def assert_ports_available(endpoints):
    seen = set()
    for host, port in endpoints:
        if (host, port) in seen:
            raise ValueError(f"Duplicate P01 test listener {host}:{port}.")
        seen.add((host, port))
        with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as listener:
            if hasattr(socket, "SO_EXCLUSIVEADDRUSE"):
                listener.setsockopt(socket.SOL_SOCKET, socket.SO_EXCLUSIVEADDRUSE, 1)
            try:
                listener.bind((host, port))
                listener.listen(1)
            except OSError as error:
                raise RuntimeError(f"P01 test listener {host}:{port} is unavailable; no process was stopped.") from error
