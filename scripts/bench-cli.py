#!/usr/bin/env python3
"""여러 graphdiff 실행 파일의 CLI 시간을 비교합니다.

    scripts/bench-cli.py DATA_DIR RUNS name=path [name=path ...]

DATA_DIR 에는 `dotnet run -c Release --project bench/GraphDiff.Bench -- dump DATA_DIR` 로 만든 입력이 있어야 합니다.
다른 프로세스의 부하가 어느 한쪽에만 걸리지 않도록 실행 파일을 번갈아 돌리고, 최솟값과 중앙값을 함께 보입니다.
CPU 는 user + sys(모든 스레드 합), 메모리는 최대 상주 크기입니다.
"""

import os
import statistics
import sys
import time

CASES = [
    ("--version", ["--version"]),
    ("github-few", ["schema", "github-few.graphql", "github-few-new.graphql"]),
    ("github", ["schema", "github.graphql", "github-new.graphql"]),
    ("synthetic", ["schema", "synthetic.graphql", "synthetic-new.graphql"]),
    ("queries-few", ["query", "queries-few.graphql", "queries-few-new.graphql"]),
    ("queries", ["query", "queries.graphql", "queries-new.graphql"]),
    ("github --strict", ["schema", "github.graphql", "github-new.graphql", "--strict"]),
    ("synthetic --strict", ["schema", "synthetic.graphql", "synthetic-new.graphql", "--strict"]),
    ("queries --strict", ["query", "queries.graphql", "queries-new.graphql", "--strict"]),
]


def run(path, args, devnull):
    start = time.perf_counter()
    pid = os.posix_spawn(path, [path, *args], os.environ, file_actions=[(os.POSIX_SPAWN_DUP2, devnull, 1)])
    _, status, usage = os.wait4(pid, 0)
    wall = (time.perf_counter() - start) * 1e3
    if os.waitstatus_to_exitcode(status) not in (0, 1):
        sys.exit(f"{path} {' '.join(args)} failed")
    rss = usage.ru_maxrss / (1024 * 1024 if sys.platform == "darwin" else 1024)
    return wall, (usage.ru_utime + usage.ru_stime) * 1e3, rss


def main():
    if len(sys.argv) < 4:
        sys.exit(__doc__)
    data, runs = sys.argv[1], int(sys.argv[2])
    tools = [(n, os.path.abspath(p)) for n, p in (a.split("=", 1) for a in sys.argv[3:])]
    os.chdir(data)
    devnull = os.open(os.devnull, os.O_WRONLY)
    print(f"{'case':<20}{'tool':<14}{'min ms':>9}{'median ms':>11}{'cpu ms':>9}{'rss MiB':>9}")
    for name, args in CASES:
        samples = {n: [] for n, _ in tools}
        for k in range(runs + 3):
            for n, path in tools:
                s = run(path, args, devnull)
                if k >= 3:
                    samples[n].append(s)
        for n, _ in tools:
            wall, cpu, rss = zip(*samples[n])
            print(f"{name:<20}{n:<14}{min(wall):>9.2f}{statistics.median(wall):>11.2f}{min(cpu):>9.2f}{statistics.median(rss):>9.1f}")


main()
