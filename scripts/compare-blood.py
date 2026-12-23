#!/usr/bin/env python3
"""F# 판과 Blood 판의 CLI 출력(stdout·stderr·종료 코드)이 바이트까지 같은지 봅니다.

    scripts/compare-blood.py FSHARP_BIN BLOOD_BIN DATA_DIR [SECONDS] [SEED]

1. DATA_DIR 의 벤치 입력마다 형식(text·json·markdown) × 기본/--strict × 방향을 모두 비교합니다.
2. SECONDS 동안 실제 정의를 섞고 깨뜨린 무작위 문서를 비교합니다. 다른 결과가 나오면 입력을 남기고 그 자리를 알립니다.

DATA_DIR 는 `dotnet run -c Release --project bench/GraphDiff.Bench -- dump DATA_DIR` 로 만듭니다.
"""

import itertools
import os
import random
import re
import subprocess
import sys
import tempfile
import time
from concurrent.futures import ThreadPoolExecutor

if len(sys.argv) < 4:
    sys.exit(__doc__)
A, B, DATA = (os.path.abspath(p) for p in sys.argv[1:4])
SECONDS = float(sys.argv[4]) if len(sys.argv) > 4 else 30
SEED = int(sys.argv[5]) if len(sys.argv) > 5 else 1
TMP = tempfile.mkdtemp(prefix="graphdiff-compare-")


def same(args):
    x, y = (subprocess.run([t, *args], capture_output=True, cwd=DATA) for t in (A, B))
    ok = (x.returncode, x.stdout, x.stderr) == (y.returncode, y.stdout, y.stderr)
    if not ok:
        print("DIFFERENT", *args, f"({x.returncode}/{y.returncode})", x.stderr[:200], y.stderr[:200])
    return ok, x.returncode


def defs(b): return [x for x in re.split(rb'(?<=\n\}\n)',b) if x]
extra=[b'"""x\n}\n y"""\ntype Zed { a: Int }\n',b'extend type Zed @a(x: {b: [1, 2.5e3, "q\\"", $v]}) { b(c: Int = 3 @deprecated(reason: "z")): [Int!]! @deprecated }\n',b'schema { query: Zed mutation: M }\n',b'directive @k(a: Int! = 1) repeatable on FIELD | OBJECT\n',b'union U = | A | B\n',b'enum E { A B @deprecated(reason: """ z """) C }\n',b'extend enum E { D }\n',b'scalar D @specifiedBy(url: "u")\n',b'type Query implements A & B { a: Int }\n',b'extend schema @l\n',b'input I { a: Int = 1, b: [E!]! = [A] }\n',b'# c } { " \n',b'\xef\xbb\xbf',b'interface N @a { id: ID! }\n']
qx=[b'{ a b { c } }\n',b'query A($x: Int! = 3 @d, $y: [S]) @z { a: b(x: $x, y: {k: "\\"v"}) @i(if: true) ... on T { c } ...F ... @s { d } a: q }\n',b'fragment F on T { a b c }\n',b'mutation { x }\n',b'subscription S { y { z } }\n',b'# hi\n',b'type X { a: Int }\n']
bad=[b'"',b'"""',b'{',b'}',b'(',b')',b'#',b'$',b'@',b'!',b'..',b'...',b'01',b'1.',b'-',b'1e',b'\\',b'\x00',b'\xff',b'\r\n',b'\n}\n',b'|',b'&',b'=',b'[',b']',b':',b',',b' ',b'a',b'9x',b'\xc3\xa9',b'"\xf0\x9f\x98\x80\x01\x7f\x08"',b'extend ',b'"d" ',b'fragment on',b'?',b'~']

def mut(r,b):
    b=bytearray(b)
    for _ in range(r.choice([1,1,1,2,4,12])):
        i=r.randrange(len(b)+1); k=r.random()
        if k<.4: b[i:i]=r.choice(bad)
        elif k<.7: del b[i:i+r.choice([1,1,2,5,40])]
        elif k<.85: j=r.randrange(len(b)+1); b[i:i]=b[j:j+r.randrange(60)]
        elif b and i<len(b): b[i]=r.randrange(256)
    return bytes(b)


G = defs(open(f"{DATA}/github.graphql", "rb").read())
Q = defs(open(f"{DATA}/queries.graphql", "rb").read())


def fuzz(n):
    r = random.Random(SEED * 1000003 + n)
    query = r.random() < 0.4
    pool, extras = (Q, qx) if query else (G, extra)
    old = [r.choice(pool) for _ in range(r.choice([0, 1, 3, 8, 30]))] + r.sample(extras, r.randrange(5))
    r.shuffle(old)
    if r.random() < 0.9:
        old = list(dict.fromkeys(old))
    new = list(old)
    for _ in range(r.randrange(4)):
        k = r.random()
        if new and k < 0.3:
            new.pop(r.randrange(len(new)))
        elif new and k < 0.5:
            r.shuffle(new)
        elif k < 0.7:
            new.insert(r.randrange(len(new) + 1), r.choice(extras + [r.choice(pool)]))
        elif new:
            i = r.randrange(len(new))
            if r.random() < 0.5:
                new[i] = mut(r, new[i])
            else:
                new[i] = re.sub(rb"\b(Int|String|first|id)\b", lambda m: r.choice([m[0], b"Int!", b"zz"]), new[i])
    a, b = b"".join(old), b"".join(new)
    if r.random() < 0.15:
        a = mut(r, a)
    if r.random() < 0.1:
        b = b.replace(b"\n", b"\r\n")
    paths = [f"{TMP}/{n}-old.graphql", f"{TMP}/{n}-new.graphql"]
    for path, data in zip(paths, (a, b)):
        with open(path, "wb") as f:
            f.write(data)
    args = ["query" if query else "schema", *paths, "-f", r.choice(["text", "json", "markdown"])]
    ok, code = same(args + (["--strict"] if r.random() < 0.4 else []))
    if ok:
        for path in paths:
            os.remove(path)
    return ok, code


def main():
    total = bad = 0
    for name in ["github", "github-few", "synthetic", "queries", "queries-few"]:
        kind = "query" if name.startswith("queries") else "schema"
        a, b = f"{name}.graphql", f"{name}-new.graphql"
        for fmt, strict, pair in itertools.product(["text", "json", "markdown"], [[], ["--strict"]], [(a, b), (b, a), (a, a)]):
            total += 1
            bad += not same([kind, *pair, "-f", fmt, *strict])[0]
    print(f"bench inputs: {total - bad}/{total} identical")
    n = fuzz_bad = 0
    codes = {0: 0, 1: 0, 2: 0}
    end = time.time() + SECONDS
    with ThreadPoolExecutor(4) as pool:
        while time.time() < end:
            for ok, code in pool.map(fuzz, range(n, n + 32)):
                fuzz_bad += not ok
                codes[code] += 1
            n += 32
    print(f"random inputs: {n - fuzz_bad}/{n} identical (exit codes {codes})")
    if fuzz_bad:
        print(f"inputs kept in {TMP}")
    else:
        os.rmdir(TMP)
    sys.exit(1 if bad or fuzz_bad else 0)


main()
