#!/usr/bin/env python3
"""What sandbox-launcher needs from the kernel it runs on, one line each: "ok" or the errno.

Run as root inside the candidate container. Changes nothing outside its own mount namespace, but for
/dev/fuse, which it creates where the platform left it out and the kernel knows FUSE.

    probe.py               print the report
    probe.py --serve 8080  answer every GET or POST with a fresh report (a session pool or a hosted
                           agent routes only HTTP); /readiness answers "ok" for a health check
"""

import ctypes
import os
import stat
import subprocess
import sys
from collections.abc import Callable
from http.server import BaseHTTPRequestHandler, HTTPServer
from pathlib import Path

# The launcher is Linux's alone; said once here so a checker on another platform reads the rest as
# the Linux it is.
if sys.platform != "linux":
    sys.exit("fuse-probe runs inside a Linux container")

CLONE_NEWNS = 0x00020000
CLONE_NEWPID = 0x20000000
MS_REC = 0x4000
MS_PRIVATE = 1 << 18
MNT_DETACH = 2
PR_SET_CHILD_SUBREAPER = 36
CAP_SYS_ADMIN = 21
# The uid the launcher drops its FUSE daemon to (sandbox-runtime's daemon_uid).
OTHER_UID = 1701

FUSE_AT = Path("/tmp/probe-fuse")
TMPFS_AT = Path("/tmp/probe-tmpfs")
CGROUP = Path("/sys/fs/cgroup")

libc = ctypes.CDLL(None, use_errno=True)


def raise_on_failure(result: int) -> None:
    """Turn a libc call's -1 into the OSError its errno names."""
    if result == -1:
        errno = ctypes.get_errno()
        raise OSError(errno, os.strerror(errno))


def mount(
    source: bytes | None,
    target: Path,
    fstype: bytes | None,
    flags: int,
    data: bytes | None,
) -> None:
    raise_on_failure(libc.mount(source, bytes(target), fstype, flags, data))


def identity() -> str:
    status = Path("/proc/self/status").read_text()
    effective = next(
        line.split()[1] for line in status.splitlines() if line.startswith("CapEff")
    )
    sys_admin = "yes" if int(effective, 16) >> CAP_SYS_ADMIN & 1 else "NO"
    return f"uid={os.getuid()} CapEff={effective} sys_admin={sys_admin}"


def kernel() -> str:
    name = os.uname()
    return f"{name.release} {name.version}"


def open_fuse() -> str:
    os.close(os.open("/dev/fuse", os.O_RDWR))
    return "ok"


def unshare(namespace: int) -> str:
    raise_on_failure(libc.unshare(namespace))
    return "ok"


def make_root_private() -> str:
    mount(None, Path("/"), None, MS_REC | MS_PRIVATE, None)
    return "ok"


def mount_tmpfs() -> str:
    TMPFS_AT.mkdir(parents=True, exist_ok=True)
    mount(b"tmpfs", TMPFS_AT, b"tmpfs", 0, None)
    return "ok"


def mount_fuse() -> str:
    """Mount a FUSE filesystem nobody serves: the mount itself is what a platform refuses."""
    descriptor = os.open("/dev/fuse", os.O_RDWR)
    FUSE_AT.mkdir(parents=True, exist_ok=True)
    options = (
        f"fd={descriptor},rootmode=40000,user_id=0,group_id=0,allow_other".encode()
    )
    mount(b"probe", FUSE_AT, b"fuse", 0, options)
    raise_on_failure(libc.umount2(bytes(FUSE_AT), MNT_DETACH))
    return "ok"


def drop_to_another_uid() -> str:
    """Drop in a child, so the probe itself stays root for the lines that follow."""
    child = os.fork()
    if child == 0:
        try:
            os.setgroups([])
            os.setgid(OTHER_UID)
            os.setuid(OTHER_UID)
        except OSError as e:
            os._exit(e.errno or 1)
        os._exit(0)
    code = os.waitstatus_to_exitcode(os.waitpid(child, 0)[1])
    if code:
        raise OSError(code, os.strerror(code))
    return "ok"


def become_subreaper() -> str:
    raise_on_failure(libc.prctl(PR_SET_CHILD_SUBREAPER, 1, 0, 0, 0))
    return "ok"


def write_cgroup() -> str:
    controllers = CGROUP / "cgroup.controllers"
    if not controllers.exists():
        return "no cgroup v2 here"
    (CGROUP / "probe").mkdir()
    (CGROUP / "probe").rmdir()
    return f"ok, controllers: {controllers.read_text().strip()}"


def kernel_knows_fuse() -> str:
    known = any(
        line.split()[-1] == "fuse"
        for line in Path("/proc/filesystems").read_text().splitlines()
    )
    return "ok" if known else "NO, fuse is not in /proc/filesystems"


def make_fuse_node() -> str:
    """Create the device a platform left out: char 10:229, which a root with CAP_MKNOD may."""
    if Path("/dev/fuse").exists():
        return "already there"
    os.mknod("/dev/fuse", 0o666 | stat.S_IFCHR, os.makedev(10, 229))
    return "ok, created"


# In the launcher's own order: each line stands on the ones before it.
CHECKS: list[tuple[str, Callable[[], str]]] = [
    ("identity", identity),
    ("kernel", kernel),
    ("/dev/fuse opens", open_fuse),
    ("unshare(CLONE_NEWNS)", lambda: unshare(CLONE_NEWNS)),
    ("mount / private", make_root_private),
    ("mount tmpfs", mount_tmpfs),
    ("mount fuse", mount_fuse),
    ("drop to another uid", drop_to_another_uid),
    ("subreaper", become_subreaper),
    ("unshare(CLONE_NEWPID)", lambda: unshare(CLONE_NEWPID)),
    ("cgroup v2 writable", write_cgroup),
    # What a platform with the capabilities and no device node still allows.
    ("kernel knows fuse", kernel_knows_fuse),
    ("mknod /dev/fuse", make_fuse_node),
    ("mount fuse, after mknod", mount_fuse),
]


def report() -> str:
    lines: list[str] = []
    for name, call in CHECKS:
        try:
            lines.append(f"{name}: {call()}")
        except OSError as e:
            lines.append(f"{name}: FAILED {e.strerror} ({e.errno})")
    return "\n".join(lines) + "\n"


class Report(BaseHTTPRequestHandler):
    def log_message(self, format: str, *args: object) -> None:
        """Say nothing per request: the report is the body."""

    def do_GET(self) -> None:
        _ = self.rfile.read(int(self.headers.get("Content-Length") or 0))
        if self.path.startswith(("/readiness", "/liveness")):
            body = b"ok\n"
        else:
            # A process of its own each time: unshare changes the caller for good.
            body = subprocess.run(
                [sys.executable, __file__], capture_output=True, check=False
            ).stdout
        self.send_response(200)
        self.send_header("Content-Type", "text/plain")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        _ = self.wfile.write(body)

    def do_POST(self) -> None:
        self.do_GET()


def main() -> None:
    if sys.argv[1:2] == ["--serve"]:
        HTTPServer(("0.0.0.0", int(sys.argv[2])), Report).serve_forever()
    _ = sys.stdout.write(report())


if __name__ == "__main__":
    main()
