# TEMPORARY (T5.01b): runs the integration tests with live names, dumps the async stacks of a test that hangs.
import glob, os, re, subprocess, sys, threading, time
root, rounds, tools, out = os.path.abspath(sys.argv[1]), int(sys.argv[2]), sys.argv[3], sys.argv[4]
os.makedirs(out, exist_ok=True)
bin_ = f"{root}/tests/service/Watchpoint.IntegrationTests/bin/Release/net10.0"
others = [p for p in glob.glob(f"{root}/tests/**/bin/Release/net10.0/*.Tests", recursive=True)
          if os.path.basename(p) == os.path.basename(p.split("/bin/")[0]) and "Contract" not in p and "Snmp" not in p]
def sh(cmd, t=240):
    try:
        return subprocess.run(cmd, shell=True, capture_output=True, text=True, timeout=t).stdout
    except subprocess.TimeoutExpired:
        return "timeout: " + cmd
end = time.time() + 23 * 60
for r in range(1, rounds + 1):
    if time.time() > end - 5 * 60:
        break
    log = open(f"{out}/run{r}.log", "w")
    p = subprocess.Popen(["./Watchpoint.IntegrationTests", "-verbose"], cwd=bin_, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, errors="replace")
    running, done, failed, lock = {}, [], [], threading.Lock()
    def read():
        for line in p.stdout:
            line = re.sub(r"\x1b\[[0-9;]*m", "", line)
            log.write(f"{time.strftime('%T')} {line}"); log.flush()
            m = re.search(r"Tests\.(\w+)(?:\(.*\))? \[(STARTING|FINISHED|FAIL)\]", line)
            if m:
                with lock:
                    if m[2] == "STARTING": running[m[1]] = time.time()
                    elif m[2] == "FAIL": failed.append(m[1])
                    else: running.pop(m[1], None); done.append(m[1])
    threading.Thread(target=read, daemon=True).start()
    load = threading.Thread(target=lambda: sh("printf '%s\\n' " + " ".join(others) + " | xargs -P 3 -I{} sh -c 'cd $(dirname {}) && timeout 200 {} >/dev/null 2>&1'", 600), daemon=True)
    load.start()
    hung = {}
    while p.poll() is None and len(done) < 206 and not hung:
        time.sleep(3)
        with lock:
            hung = {k: v for k, v in running.items() if time.time() - v > 240}
    print(f"round {r}: finished {len(done)}, failed {failed}, hung {list(hung)}", flush=True)
    if hung:
        for c in sh("docker ps -q").split():
            print(sh(f"docker exec {c} psql -U postgres -xc \"select datname,pid,state,wait_event_type,wait_event,now()-query_start age,left(query,200) q from pg_stat_activity where backend_type='client backend'\" 2>/dev/null"))
        dump = f"/tmp/hang{r}.dmp"
        print(sh(f"{tools}/dotnet-dump collect -p {p.pid} -o {dump}"))
        stacks = sh(f"{tools}/dotnet-dump analyze {dump} -c 'dumpasync --stats' -c 'dumpasync --fields' -c 'clrstack -all' -c exit", 400)
        open(f"{out}/hang{r}.txt", "w").write(stacks)
        plain = sh(f"{tools}/dotnet-dump analyze {dump} -c dumpasync -c exit", 400)
        open(f"{out}/async{r}.txt", "w").write(plain)
        print(plain[:60000], flush=True)
        os.remove(dump) if os.path.exists(dump) else None
    p.kill()
    sh("docker ps -q | xargs -r docker rm -f"); load.join(300)
    if hung:
        sys.exit(1)
