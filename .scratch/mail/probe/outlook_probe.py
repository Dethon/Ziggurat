#!/usr/bin/env python3
"""Asks a NEW, EMPTY Outlook.com test account what Microsoft's docs leave open (ticket 01).

Standard library only. Everything secret stays outside the repository, in one directory:

    ~/.config/ziggurat-mail-probe/app.json      {"client_id": "...", "client_secret": "..."}   written by hand
    ~/.config/ziggurat-mail-probe/token.json    written by `login`

    outlook_probe.py login             signs the test account in, through the browser
    outlook_probe.py run [name ...]    runs every probe, or the named ones, and prints what each found
    outlook_probe.py clean             removes what the probes left in the mailbox

The answers printed hold no token, address or message text, so they can go into the ticket as they are.
"""
import base64
import concurrent.futures
import hashlib
import http.server
import json
import os
import pathlib
import secrets
import sys
import time
import urllib.error
import urllib.parse
import urllib.request

HOME = pathlib.Path(os.environ.get("MAIL_PROBE_HOME", pathlib.Path.home() / ".config/ziggurat-mail-probe"))
GRAPH = os.environ.get("MAIL_PROBE_GRAPH", "https://graph.microsoft.com/v1.0")
LOGIN = os.environ.get("MAIL_PROBE_LOGIN", "https://login.microsoftonline.com/consumers/oauth2/v2.0")
REDIRECT = "http://localhost:8400/callback"
SCOPES = ("offline_access openid profile email Mail.ReadWrite Mail.Send MailboxSettings.ReadWrite Contacts.ReadWrite")
IMMUTABLE = {"Prefer": 'IdType="ImmutableId"'}
MARK = "ziggurat-probe"
MOVES = int(os.environ.get("MAIL_PROBE_MOVES", "2000"))
SIZES = [int(size) for size in os.environ.get("MAIL_PROBE_SIZES", "3 20 22 24").split()]


# ---- signing in ----------------------------------------------------------------------------------------------------

def read(name):
    return json.loads((HOME / name).read_text())


def keep(name, value):
    path = HOME / name
    with open(os.open(path, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600), "w") as file:
        json.dump(value, file)


def token_call(form):
    app = read("app.json")
    form = {"client_id": app["client_id"], "client_secret": app["client_secret"], **form}
    request = urllib.request.Request(f"{LOGIN}/token", urllib.parse.urlencode(form).encode())
    try:
        with urllib.request.urlopen(request, timeout=60) as answer:
            token = json.load(answer)
    except urllib.error.HTTPError as error:
        said = json.loads(error.read() or b"{}")
        sys.exit(f"sign-in refused: {said.get('error')}: {said.get('error_description', '').splitlines()[:1]}")
    token["expires_at"] = time.time() + token["expires_in"]
    return token


def login():
    verifier, state = secrets.token_urlsafe(64), secrets.token_urlsafe(16)
    challenge = base64.urlsafe_b64encode(hashlib.sha256(verifier.encode()).digest()).rstrip(b"=").decode()
    came_back = {}

    class Callback(http.server.BaseHTTPRequestHandler):
        def do_GET(self):
            query = dict(urllib.parse.parse_qsl(urllib.parse.urlparse(self.path).query))
            if query.get("state") == state:
                came_back.update(query)
            self.send_response(200)
            self.end_headers()
            self.wfile.write(b"Done. You can close this page.")

        def log_message(self, *_):
            pass

    print("Open this and sign in with the NEW TEST ACCOUNT, not your own:\n")
    print(f"{LOGIN}/authorize?" + urllib.parse.urlencode({
        "client_id": read("app.json")["client_id"], "response_type": "code", "redirect_uri": REDIRECT,
        "scope": SCOPES, "state": state, "prompt": "select_account",
        "code_challenge": challenge, "code_challenge_method": "S256"}) + "\n", flush=True)
    with http.server.HTTPServer(("127.0.0.1", 8400), Callback) as server:
        while not came_back:
            server.handle_request()
    if "code" not in came_back:
        sys.exit(f"Microsoft refused: {came_back.get('error')}: {came_back.get('error_description')}")
    keep("token.json", token_call({
        "grant_type": "authorization_code", "code": came_back["code"], "redirect_uri": REDIRECT, "code_verifier": verifier}))
    print("Signed in. Next: outlook_probe.py run")


def refreshed():
    token = token_call({"grant_type": "refresh_token", "refresh_token": read("token.json")["refresh_token"], "scope": SCOPES})
    keep("token.json", token)
    return token


def bearer():
    token = read("token.json")
    return (token if token["expires_at"] > time.time() + 300 else refreshed())["access_token"]


# ---- Graph ---------------------------------------------------------------------------------------------------------

class Refused(Exception):
    def __init__(self, status, code, headers):
        super().__init__(f"{status} {code}")
        self.status, self.code, self.headers = status, code, headers


def graph(method, path, body=None, headers=None):
    url = path if path.startswith("http") else GRAPH + path
    data = body if isinstance(body, bytes) else None if body is None else json.dumps(body).encode()
    request = urllib.request.Request(url, data, method=method, headers={
        "Authorization": f"Bearer {bearer()}", "Content-Type": "application/json", **IMMUTABLE, **(headers or {})})
    try:
        with urllib.request.urlopen(request, timeout=120) as answer:
            said = answer.read()
            return json.loads(said) if said else {}
    except urllib.error.HTTPError as error:
        try:
            code = json.loads(error.read())["error"]["code"]
        except (ValueError, KeyError, TypeError):
            code = "(no code)"
        raise Refused(error.code, code, dict(error.headers)) from None


def query(path, **options):
    return f"{path}?" + urllib.parse.urlencode({f"${name}": value for name, value in options.items()})


def refusal_of(call):
    try:
        call()
        return "accepted"
    except Refused as refused:
        return f"refused, {refused}"


def folder(name):
    found = graph("GET", query("/me/mailFolders", filter=f"displayName eq '{MARK}-{name}'"))["value"]
    return found[0]["id"] if found else graph("POST", "/me/mailFolders", {"displayName": f"{MARK}-{name}"})["id"]


def message(number, words="", day=None):
    # PR_MESSAGE_DELIVERY_TIME, or every message made in one run was received in the same second.
    received = [{"id": "SystemTime 0x0E06", "value": f"2026-01-{day:02d}T09:00:00Z"}] if day else []
    return {
        "subject": f"{MARK} {number:05d} {words}".strip(),
        "body": {"contentType": "Text", "content": f"Probe message {number}. {words}"},
        "from": {"emailAddress": {"address": f"sender{number % 40}@example.com"}},
        # PR_MESSAGE_FLAGS 1: a message that was received, not a draft.
        "singleValueExtendedProperties": [{"id": "Integer 0x0E07", "value": "1"}, *received],
    }


def batches(requests, at_once=4, size=20, in_turn=False):
    """Every request, `size` to a batch and `at_once` batches at a time, throttled ones again after the wait they name.
    `in_turn`: each request of a batch waits for the one before it, where Graph otherwise runs them side by side."""
    waiting, answers, throttled, waits = list(enumerate(requests)), {}, 0, []

    def send(some):
        body = {"requests": [
            {"id": str(at), "method": r["method"], "url": r["url"], "headers": {"Content-Type": "application/json", **IMMUTABLE},
             **({"dependsOn": [str(some[place - 1][0])]} if in_turn and place else {}),
             **({"body": r["body"]} if "body" in r else {})} for place, (at, r) in enumerate(some)]}
        return graph("POST", "/$batch", body)["responses"]

    with concurrent.futures.ThreadPoolExecutor(at_once) as pool:
        while waiting:
            parts = [waiting[i:i + size] for i in range(0, len(waiting), size)]
            said = [one for part in pool.map(send, parts) for one in part]
            # 424: not run, since the one it waited for was throttled.
            again = [one for one in said if one["status"] in (424, 429, 503)]
            answers.update({int(one["id"]): one for one in said if one not in again})
            throttled += len(again)
            by_id = dict(waiting)
            waiting = [(int(one["id"]), by_id[int(one["id"])]) for one in again]
            if again:
                named = [int((one.get("headers") or {}).get("Retry-After", 0)) for one in again]
                waits.append(max(named) or 5)
                time.sleep(waits[-1])
    return [answers[at] for at in range(len(requests))], throttled, waits


# ---- the questions ---------------------------------------------------------------------------------------------------

def probe_sign_in():
    before = read("token.json")
    after = refreshed()
    return {
        "scopes granted": before["scope"],
        "access token lives (s)": before["expires_in"],
        "says how long the refresh token lives": before.get("refresh_token_expires_in", "no"),
        "a refresh answers another refresh token": after["refresh_token"] != before["refresh_token"],
    }


def probe_ids():
    here, there = folder("a"), folder("b")
    made = graph("POST", f"/me/mailFolders/{here}/messages", message(1, "ids"))["id"]
    listed = [m["id"] for m in graph("GET", f"/me/mailFolders/{here}/messages/delta")["value"]]
    folders = [f["id"] for f in graph("GET", "/me/mailFolders/delta")["value"]]
    moved = graph("POST", f"/me/messages/{made}/move", {"destinationId": there})["id"]
    return {
        "message delta answers the immutable id": made in listed,
        "folder delta answers the immutable id": here in folders,
        "the id survives a move": moved == made,
        "and still opens the message": refusal_of(lambda: graph("GET", f"/me/messages/{made}")),
    }


def probe_moves():
    here, there = folder("a"), folder("b")
    started = time.monotonic()
    made, made_throttled, _ = batches([
        {"method": "POST", "url": f"/me/mailFolders/{here}/messages", "body": message(n, "move")} for n in range(MOVES)], in_turn=True)
    ids = [one["body"]["id"] for one in made if one["status"] == 201]
    making = time.monotonic() - started
    started = time.monotonic()
    moved, throttled, waits = batches([
        {"method": "POST", "url": f"/me/messages/{one}/move", "body": {"destinationId": there}} for one in ids], in_turn=True)
    return {
        "messages made": f"{len(ids)} of {MOVES} in {making:.0f} s, {made_throttled} throttled",
        "moved": f"{sum(one['status'] == 201 for one in moved)} in {time.monotonic() - started:.0f} s",
        "throttled inside a batch": throttled,
        "waits taken (s)": waits,
        "other statuses": sorted({one["status"] for one in moved} - {201}),
    }


def probe_pace():
    """The same moves handed over in other ways, a quiet minute before each: which is fastest, and which is throttled."""
    here, there, found = folder("a"), folder("b"), {}
    ids = [m["id"] for m in graph("GET", query(f"/me/mailFolders/{there}/messages", select="id", top=300))["value"]]
    for ways in ({"at_once": 4, "size": 20, "in_turn": True}, {"at_once": 1, "size": 4}, {"at_once": 4, "size": 1},
                 {"at_once": 1, "size": 20, "in_turn": True}):
        time.sleep(60)
        started = time.monotonic()
        moved, throttled, waits = batches(
            [{"method": "POST", "url": f"/me/messages/{one}/move", "body": {"destinationId": here}} for one in ids], **ways)
        taken = time.monotonic() - started
        found[", ".join(f"{name} {value}" for name, value in ways.items())] = (
            f"{sum(one['status'] == 201 for one in moved)} in {taken:.0f} s, {len(ids) / taken:.1f} a second, "
            f"{throttled} to do again, {sum(waits)} s waited")
        here, there = there, here
    return found


def probe_first_copy():
    """How long the index takes to fill: every message of the folder the moves went to, by delta."""
    fields = "subject,from,toRecipients,receivedDateTime,isRead,flag,hasAttachments,bodyPreview,internetMessageId,conversationId"
    at, pages, count, started = query(f"/me/mailFolders/{folder('b')}/messages/delta", select=fields), [], 0, time.monotonic()
    while at:
        page = graph("GET", at, headers={"Prefer": 'IdType="ImmutableId", odata.maxpagesize=1000'})
        pages.append(len(page["value"]))
        count, at, cursor = count + len(page["value"]), page.get("@odata.nextLink"), page.get("@odata.deltaLink")
    return {
        "messages": f"{count} in {len(pages)} pages, {time.monotonic() - started:.0f} s",
        "largest page, asked for 1000": max(pages),
        "nothing changed since": len(graph("GET", cursor)["value"]) == 0,
    }


def probe_search():
    here, there = folder("a"), folder("b")
    word = f"quince{secrets.token_hex(3)}"
    # Made in no order, so an answer in the order they were made is told from one by date.
    for at, (place, day) in enumerate([(here, 5), (here, 9), (here, 2), (here, 7), (there, 6)]):
        graph("POST", f"/me/mailFolders/{place}/messages", message(90000 + at, word, day))
    asked = query(f"/me/mailFolders/{here}/messages", search=f'"{word}"', select="receivedDateTime,parentFolderId")
    started, found = time.monotonic(), []
    while time.monotonic() - started < 300 and len(found) < 4:
        found = graph("GET", asked)["value"]
        time.sleep(0 if len(found) >= 4 else 10)
    dates = [m["receivedDateTime"] for m in found]
    return {
        "found": f"{len(found)} of 4 after {time.monotonic() - started:.0f} s",
        "all of them in the folder asked": bool(found) and all(m["parentFolderId"] == here for m in found),
        "newest first": dates == sorted(dates, reverse=True),
        "the days in the order answered": [int(date[8:10]) for date in dates],
        "with an order asked": refusal_of(lambda: graph("GET", asked + "&%24orderby=receivedDateTime%20asc")),
        "with a filter beside it": refusal_of(lambda: graph("GET", asked + "&%24filter=isRead%20eq%20false")),
    }


def probe_rules():
    rules, there = "/me/mailFolders/inbox/messageRules", folder("b")
    file = {"moveToFolder": there}
    somebody = [{"emailAddress": {"address": "nobody@example.com"}}]

    def takes(conditions, actions, **more):
        made = []
        said = refusal_of(lambda: made.append(graph("POST", rules, {
            "displayName": f"{MARK}-rule", "sequence": 1, "isEnabled": False, "conditions": conditions, "actions": actions, **more})))
        for rule in made:
            # Taken is not kept: what was asked is read back off the rule itself.
            kept = graph("GET", f"{rules}/{rule['id']}")
            asked = {"conditions": conditions, "actions": actions, **more}
            lost = [f"{part}.{name}" for part, names in asked.items() for name in names
                    if name not in {key for key, value in (kept.get(part) or {}).items() if value not in (None, [], False)}]
            graph("DELETE", f"{rules}/{rule['id']}")
            said += f", but lost {', '.join(lost)}" if lost else " and kept"
        return said

    rule = graph("POST", rules, {
        "displayName": f"{MARK}-rule", "sequence": 1, "isEnabled": True,
        "conditions": {"senderContains": ["nobody"]}, "actions": file})
    at = f"{rules}/{rule['id']}"
    conditions = {
        "senderContains": ["x"], "fromAddresses": somebody, "sentToAddresses": somebody, "subjectContains": ["x"],
        "bodyContains": ["x"], "bodyOrSubjectContains": ["x"], "headerContains": ["x"], "recipientContains": ["x"],
        "hasAttachments": True, "importance": "high", "sentToMe": True, "sentOnlyToMe": True, "sentCcMe": True,
        "notSentToMe": True, "isAutomaticReply": True, "isMeetingRequest": True, "withinSizeRange": {"minimumSize": 1, "maximumSize": 9},
        "categories": ["x"]}
    actions = {
        "copyToFolder": there, "delete": True, "markAsRead": True, "markImportance": "high", "assignCategories": ["x"],
        "stopProcessingRules": True}
    return {
        "changed": refusal_of(lambda: graph("PATCH", at, {"conditions": {"subjectContains": ["other"]}})),
        "turned off": refusal_of(lambda: graph("PATCH", at, {"isEnabled": False})),
        "removed": refusal_of(lambda: graph("DELETE", at)),
        "conditions": {name: takes({name: value}, file) for name, value in conditions.items()},
        "actions": {name: takes({"senderContains": ["x"]}, {name: value}) for name, value in actions.items()},
        "exceptions": takes({"senderContains": ["x"]}, file, exceptions={"subjectContains": ["y"]}),
    }


def probe_contacts():
    made = graph("POST", "/me/contacts", {
        "givenName": MARK, "surname": "Contact", "emailAddresses": [{"address": "nobody@example.com", "name": MARK}]})
    changed = refusal_of(lambda: graph("PATCH", f"/me/contacts/{made['id']}", {"jobTitle": "Probe"}))
    graph("DELETE", f"/me/contacts/{made['id']}")
    time.sleep(5)
    deleted = graph("GET", query("/me/mailFolders/deleteditems/messages", select="subject", top=50))["value"]
    bin_id = graph("GET", "/me/mailFolders/deleteditems")["id"]
    where = []
    opened = refusal_of(lambda: where.append(graph("GET", f"/me/contacts/{made['id']}")["parentFolderId"]))
    home = made["parentFolderId"]
    # A change of folder is answered 200 and not made, so what counts is where the contact is after each.
    restored = {
        "changing the folder it is in": refusal_of(lambda: graph("PATCH", f"/me/contacts/{made['id']}", {"parentFolderId": home})),
        "moving it as a contact": refusal_of(lambda: graph("POST", f"/me/contacts/{made['id']}/move", {"destinationId": home})),
        "moving it as a message": refusal_of(lambda: graph("POST", f"/me/messages/{made['id']}/move", {"destinationId": home})),
    }
    time.sleep(5)
    listed = [c["id"] for c in graph("GET", query("/me/contacts", select="id", top=100))["value"]]
    return {
        "changed": changed,
        "opened after it is removed": opened,
        "where it is then": ("Deleted Items" if where[0] == bin_id else "the folder it was in" if where[0] == home else "another folder") if where else "gone",
        "answers to putting it back": restored,
        "among the contacts again after those": made["id"] in listed,
        "listed among Deleted Items' messages": any(MARK in (m.get("subject") or "") for m in deleted),
        "to look at by hand": "https://outlook.live.com/people/ , under Deleted: is it there, and does Restore work?",
    }


def probe_drafts():
    def draft_made():
        return graph("POST", "/me/messages", {
            "subject": f"{MARK} draft", "body": {"contentType": "HTML", "content": "<p>Finish <b>me</b>.</p>"},
            "toRecipients": [{"emailAddress": {"address": "nobody@example.com"}}]})

    def attach(megabytes):
        # A draft of its own for each size, or the ones before it would count.
        draft = draft_made()
        size = megabytes * 1024 * 1024
        session = graph("POST", f"/me/messages/{draft['id']}/attachments/createUploadSession", {
            "AttachmentItem": {"attachmentType": "file", "name": f"{megabytes}.bin", "size": size}})
        part = 320 * 1024 * 10
        for start in range(0, size, part):
            data = bytes(min(part, size - start))
            # The session's own url carries its leave: a token beside it is refused.
            request = urllib.request.Request(session["uploadUrl"], data, method="PUT", headers={
                "Content-Type": "application/octet-stream", "Content-Range": f"bytes {start}-{start + len(data) - 1}/{size}"})
            try:
                urllib.request.urlopen(request, timeout=120).close()
            except urllib.error.HTTPError as error:
                wait = error.headers.get("Retry-After")
                raise Refused(error.code, f"at byte {start}" + (f", to wait {wait} s" if wait else ""), dict(error.headers)) from None

    # Few and together under 150 MB: uploads are throttled by how much was sent in five minutes.
    draft_made()
    return {
        "attached (MB)": {size: refusal_of(lambda size=size: attach(size)) for size in SIZES},
        "to look at by hand": f"open the draft '{MARK} draft' in Outlook on the web: can it be changed and sent from there?",
    }


PROBES = {name.removeprefix("probe_"): call for name, call in list(globals().items()) if name.startswith("probe_")}


def run(names):
    unknown = [name for name in names if name not in PROBES]
    if unknown:
        sys.exit(f"no such probe: {', '.join(unknown)}. There are: {', '.join(PROBES)}")
    # The probes make, move and remove mail. A mailbox somebody uses is not the test account this is for.
    inbox = graph("GET", "/me/mailFolders/inbox")
    if inbox["totalItemCount"] > 25:
        sys.exit(f"this mailbox has {inbox['totalItemCount']} messages in its Inbox: it is no new test account, so nothing ran")
    for name in names or PROBES:
        started = time.monotonic()
        try:
            found = PROBES[name]()
        except Refused as refused:
            found = {"stopped": str(refused)}
        print(json.dumps({name: found, "seconds": round(time.monotonic() - started)}, indent=2, ensure_ascii=False), flush=True)


def clean():
    for one in graph("GET", query("/me/mailFolders", top=100))["value"]:
        if one["displayName"].startswith(f"{MARK}-"):
            graph("DELETE", f"/me/mailFolders/{one['id']}")
            print(f"removed the folder {one['displayName']}")
    for rule in graph("GET", "/me/mailFolders/inbox/messageRules")["value"]:
        if rule["displayName"].startswith(f"{MARK}-"):
            graph("DELETE", f"/me/mailFolders/inbox/messageRules/{rule['id']}")
            print("removed a rule")
    for draft in graph("GET", query("/me/mailFolders/drafts/messages", select="subject", top=100))["value"]:
        if (draft.get("subject") or "").startswith(MARK):
            graph("DELETE", f"/me/messages/{draft['id']}")
            print("removed a draft")


if __name__ == "__main__":
    match sys.argv[1:]:
        case ["login"]:
            login()
        case ["run", *names]:
            run(names)
        case ["clean"]:
            clean()
        case _:
            sys.exit(__doc__)
