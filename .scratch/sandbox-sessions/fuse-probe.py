#!/usr/bin/env python3
# What sandbox-launcher needs from the kernel it runs on, one line each: "ok" or the errno.
# Run as root inside the candidate container. Changes nothing outside its own mount namespace.
#   probe.py               print the report
#   probe.py --serve 8080  answer every GET with a fresh report (a session pool routes only HTTP)
import ctypes, os, subprocess, sys

if sys.argv[1:2] == ["--serve"]:
    from http.server import BaseHTTPRequestHandler, HTTPServer

    class Report(BaseHTTPRequestHandler):
        def do_GET(self):
            # A process of its own each time: unshare changes the caller for good.
            body = subprocess.run([sys.executable, __file__], capture_output=True).stdout
            self.send_response(200)
            self.send_header("Content-Type", "text/plain")
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)

    HTTPServer(("0.0.0.0", int(sys.argv[2])), Report).serve_forever()

libc = ctypes.CDLL(None, use_errno=True)
CLONE_NEWNS, CLONE_NEWPID, MS_REC, MS_PRIVATE = 0x00020000, 0x20000000, 0x4000, 1 << 18


def check(name, call):
    try:
        print(f"{name}: {call() or 'ok'}")
    except OSError as e:
        print(f"{name}: FAILED {os.strerror(e.errno)} ({e.errno})")


def sys_call(result):
    if result == -1:
        raise OSError(ctypes.get_errno(), "")


def caps():
    eff = next(l.split()[1] for l in open("/proc/self/status") if l.startswith("CapEff"))
    return f"uid={os.getuid()} CapEff={eff} sys_admin={'yes' if int(eff, 16) >> 21 & 1 else 'NO'}"


def fuse_mount():
    fd = os.open("/dev/fuse", os.O_RDWR)
    os.makedirs("/tmp/probe-fuse", exist_ok=True)
    opts = f"fd={fd},rootmode=40000,user_id=0,group_id=0,allow_other".encode()
    sys_call(libc.mount(b"probe", b"/tmp/probe-fuse", b"fuse", 0, opts))
    sys_call(libc.umount2(b"/tmp/probe-fuse", 2))


def drop_uid():
    pid = os.fork()
    if pid == 0:
        try:
            os.setgroups([]); os.setgid(1701); os.setuid(1701)
            os._exit(0)
        except OSError as e:
            os._exit(e.errno or 1)
    code = os.waitstatus_to_exitcode(os.waitpid(pid, 0)[1])
    if code:
        raise OSError(code, "")


def cgroup():
    if not os.path.exists("/sys/fs/cgroup/cgroup.controllers"):
        return "no cgroup v2 here"
    os.mkdir("/sys/fs/cgroup/probe"); os.rmdir("/sys/fs/cgroup/probe")
    return "ok, controllers: " + open("/sys/fs/cgroup/cgroup.controllers").read().strip()


check("identity", caps)
check("kernel", lambda: " ".join(os.uname()[2:4]))
check("/dev/fuse opens", lambda: os.close(os.open("/dev/fuse", os.O_RDWR)))
check("unshare(CLONE_NEWNS)", lambda: sys_call(libc.unshare(CLONE_NEWNS)))
check("mount / private", lambda: sys_call(libc.mount(None, b"/", None, MS_REC | MS_PRIVATE, None)))
check("mount tmpfs", lambda: (os.makedirs("/tmp/probe-tmpfs", exist_ok=True),
                              sys_call(libc.mount(b"tmpfs", b"/tmp/probe-tmpfs", b"tmpfs", 0, None)))[0])
check("mount fuse", fuse_mount)
check("drop to another uid", drop_uid)
check("subreaper", lambda: sys_call(libc.prctl(36, 1, 0, 0, 0)))
check("unshare(CLONE_NEWPID)", lambda: sys_call(libc.unshare(CLONE_NEWPID)))
check("cgroup v2 writable", cgroup)
