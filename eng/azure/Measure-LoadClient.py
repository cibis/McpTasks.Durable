"""Load client of the Azure load measurement (CLD-081). Python standard library only, no credentials.

  python Measure-LoadClient.py --base-url https://<app fqdn> --rate 10 --seconds 180 --out <dir>

Starts `--rate` tasks per second for `--seconds` against the sample server (tools `sleep` and `ask`, owner header
`X-Sample-Owner`, one owner per task): 10 % are cancelled, 10 % are answered (the `ask` tool), the rest run 2 to 5 s.
Every task is followed with tasks/get every `--poll` seconds until it ends. Writes <out>/tasks.csv (one row per task,
unix seconds) and <out>/summary.json (counts, errors, percentiles in ms). Stops early, exit code 3, when more than
`--abort-share` of at least 50 finished tasks are in error. Exit code 0 otherwise (errors are data, not failures).
"""
import argparse, csv, http.client, json, os, random, ssl, sys, threading, time, urllib.parse

META = {
    "io.modelcontextprotocol/protocolVersion": "2026-07-28",
    "io.modelcontextprotocol/clientInfo": {"name": "load-measure", "version": "1"},
    "io.modelcontextprotocol/clientCapabilities": {
        "elicitation": {"form": {}}, "extensions": {"io.modelcontextprotocol/tasks": {}}},
}
FIELDS = ["i", "kind", "task", "t_sent", "t_reply", "t_running", "c_sent", "c_reply", "t_final", "final", "runner", "error", "owner"]
END = ("cancelled", "completed", "failed")
_local = threading.local()
_gets, _lock = [], threading.Lock()


def call(base, owner, method, name, params):
    """Returns (json or {'http': code}, t_sent, t_reply). One keep-alive connection per thread."""
    u = urllib.parse.urlparse(base)
    body = json.dumps({"jsonrpc": "2.0", "id": 1, "method": method, "params": {**params, "_meta": META}}).encode()
    hdr = {"Content-Type": "application/json", "Accept": "application/json, text/event-stream",
           "MCP-Protocol-Version": "2026-07-28", "Mcp-Method": method, "Mcp-Name": name, "X-Sample-Owner": owner}
    for attempt in (1, 2):
        c = getattr(_local, "c", None)
        if c is None:
            cls = http.client.HTTPSConnection if u.scheme == "https" else http.client.HTTPConnection
            c = cls(u.hostname, u.port, timeout=60)
            _local.c = c
        t_sent = time.time()
        try:
            c.request("POST", "/mcp", body, hdr)
            r = c.getresponse()
            text = r.read().decode()
            t_reply = time.time()
            break
        except Exception:
            c.close()
            _local.c = None
            if attempt == 2:
                raise
    if not text.lstrip().startswith("{"):
        for line in text.splitlines():
            if line.startswith("data:") and len(line) > 6:
                text = line[5:]
    try:
        return json.loads(text), t_sent, t_reply
    except Exception:
        return {"http": r.status}, t_sent, t_reply


def get(base, owner, task):
    r, ts, tr = call(base, owner, "tasks/get", task, {"taskId": task})
    with _lock:
        _gets.append((tr - ts) * 1000)
    return r.get("result")


def wait_for(base, owner, task, pred, limit, poll):
    end = time.time() + limit
    while time.time() < end:
        t = get(base, owner, task)
        if t is not None and pred(t):
            return t
        time.sleep(poll)
    raise RuntimeError("timeout waiting for task")


def running(t):
    return " on " in (t.get("statusMessage") or "") or t["status"] in END or t["status"] == "input_required"


def runner_of(t):
    m = t.get("statusMessage") or ""
    return m.rsplit(" ", 1)[1] if " on " in m else ""


def life(a, i, kind, secs):
    owner = f"lm{a.prefix}-{i}"
    row = {f: "" for f in FIELDS}
    row.update(i=i, kind=kind, owner=owner)
    try:
        tool, args = ("ask", {"question": "Continue?", "marker": owner}) if kind == "answer" else \
                     ("sleep", {"seconds": 120 if kind == "cancel" else secs, "marker": owner})
        r, ts, tr = call(a.base_url, owner, "tools/call", tool, {"name": tool, "arguments": args})
        if "result" not in r or "taskId" not in r["result"]:
            raise RuntimeError("not started: " + str(r)[:160])
        task = r["result"]["taskId"]
        row.update(task=task, t_sent=ts, t_reply=tr)
        want = (lambda t: t["status"] == "input_required") if kind == "answer" else running
        t = wait_for(a.base_url, owner, task, want, a.wait_limit, a.poll)
        row.update(t_running=time.time(), runner=runner_of(t))
        if kind == "cancel":
            r, cs, cr = call(a.base_url, owner, "tasks/cancel", task, {"taskId": task})
            row.update(c_sent=cs, c_reply=cr, error="" if "result" in r else str(r)[:120])
        elif kind == "answer":
            key = next(iter(t["inputRequests"]))
            r, cs, cr = call(a.base_url, owner, "tasks/update", task, {"taskId": task, "inputResponses": {
                key: {"action": "accept", "content": {"answer": "yes"}}}})
            row.update(c_sent=cs, c_reply=cr, error="" if "result" in r else str(r)[:120])
        f = wait_for(a.base_url, owner, task, lambda x: x["status"] in END, a.wait_limit, a.poll)
        row.update(final=f["status"], t_final=time.time())
        if kind == "cancel" and f["status"] != "cancelled":
            row["error"] = row["error"] or "cancel did not end as cancelled: " + f["status"]
        if kind == "answer" and f["status"] != "completed":
            row["error"] = row["error"] or "answered task ended as " + f["status"]
    except Exception as e:
        row["error"] = row["error"] or repr(e)[:160]
        row["t_final"] = row["t_final"] or time.time()
    return row


def pct(values, p):
    v = sorted(values)
    return round(v[min(len(v) - 1, int(p / 100.0 * len(v)))], 1) if v else None


def stats(values):
    return {"n": len(values), "p50": pct(values, 50), "p90": pct(values, 90), "p99": pct(values, 99),
            "max": round(max(values), 1) if values else None}


def ms(rows, a, b):
    return [(float(r[b]) - float(r[a])) * 1000 for r in rows if r[a] != "" and r[b] != "" and not r["error"]]


def summarize(rows, started, ended):
    done = [r for r in rows if r["t_final"] != ""]
    errors = [r for r in rows if r["error"]]
    cancels = [r for r in rows if r["kind"] == "cancel"]
    answers = [r for r in rows if r["kind"] == "answer"]
    return {"tasks": len(rows), "errors": len(errors), "error_share": round(len(errors) / max(1, len(rows)), 4),
            "error_samples": sorted({r["error"][:100] for r in errors})[:10],
            "seconds": round(ended - started, 1),
            "by_final": {s: sum(1 for r in rows if r["final"] == s) for s in set(r["final"] for r in rows)},
            "submit_ms": stats(ms(rows, "t_sent", "t_reply")),
            "pickup_ms": stats(ms([r for r in rows if r["kind"] == "sleep" or r["kind"] == "plain"], "t_reply", "t_running")),
            "cancel_call_ms": stats(ms(cancels, "c_sent", "c_reply")),
            "cancel_to_cancelled_ms": stats(ms(cancels, "c_sent", "t_final")),
            "answer_call_ms": stats(ms(answers, "c_sent", "c_reply")),
            "answer_to_completed_ms": stats(ms(answers, "c_sent", "t_final")),
            "total_ms_plain": stats(ms([r for r in rows if r["kind"] == "plain"], "t_sent", "t_final")),
            "read_ms": stats(list(_gets)), "finished": len(done)}


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--base-url", required=True)
    p.add_argument("--rate", type=float, required=True)
    p.add_argument("--seconds", type=int, default=180)
    p.add_argument("--out", required=True)
    p.add_argument("--poll", type=float, default=0.3)
    p.add_argument("--dmin", type=int, default=2)
    p.add_argument("--dmax", type=int, default=5)
    p.add_argument("--wait-limit", type=int, default=120)
    p.add_argument("--abort-share", type=float, default=0.2)
    p.add_argument("--prefix", default=str(int(time.time())))
    a = p.parse_args()
    os.makedirs(a.out, exist_ok=True)
    rng = random.Random(12345)
    plan = [(i, "cancel" if i % 10 == 0 else "answer" if i % 10 == 1 else "plain", rng.randint(a.dmin, a.dmax))
            for i in range(int(a.rate * a.seconds))]
    rows, aborted = [], False
    t0 = time.time() + 1

    def run(i, kind, secs):
        r = life(a, i, kind, secs)
        with _lock:
            rows.append(r)

    threads = []
    for i, kind, secs in plan:
        d = t0 + i / a.rate - time.time()
        if d > 0:
            time.sleep(d)
        with _lock:
            n, e = len(rows), sum(1 for r in rows if r["error"])
        if n >= 50 and e / n > a.abort_share:
            aborted = True
            break
        th = threading.Thread(target=run, args=(i, kind, secs), daemon=True)
        th.start()
        threads.append(th)
    for th in threads:
        th.join(timeout=a.wait_limit * 2 + 30)
    ended = time.time()
    with _lock:
        out = sorted(rows, key=lambda r: r["i"])
    with open(os.path.join(a.out, "tasks.csv"), "w", newline="") as fh:
        w = csv.DictWriter(fh, FIELDS)
        w.writeheader()
        w.writerows(out)
    s = summarize(out, t0, ended)
    s.update(rate=a.rate, planned=len(plan), aborted=aborted, started_utc=t0, ended_utc=ended)
    with open(os.path.join(a.out, "summary.json"), "w") as fh:
        json.dump(s, fh, indent=1)
    print(json.dumps({k: s[k] for k in ("tasks", "errors", "error_share", "aborted")}))
    return 3 if aborted else 0


if __name__ == "__main__":
    sys.exit(main())
