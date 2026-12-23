# graphdiff (Blood)

F# 판 graphdiff 를 [Blood](https://github.com/anomalyco/blood) 0.0.19 로 옮긴 것입니다. 명령·옵션·출력·종료 코드가
같습니다. 다른 점은 셋입니다: 없는 파일 같은 입출력 오류의 문구, `stats` 의 출력 모양, 라이브러리 API(.NET 용 진입점 없음).

```sh
# Blood 설치: https://github.com/anomalyco/blood
cd blood
blood check && blood lint && blood test --release
blood build graphdiff.main -o graphdiff
```

## F# 판과 다른 구현

알고리즘(64바이트 블록 렉서, u64 로 묶은 토큰·타입, 인터너, merge-join diff, 머리 모드 + 맞추기 증분)은 같습니다.

- 경로 문자열을 멤버마다 만들지 않고, 바뀐 것이 있을 때만 버퍼 하나에 붙였다 뗍니다. 메시지도 버퍼 하나에 이어 붙입니다.
  언어가 아니라 구현에서 오는 이득이므로, 전체 diff 의 차이를 모두 언어 차이로 보면 안 됩니다.
- 토큰 배열은 풀에서 빌리지 않고 새로 잡습니다.

그 뒤 Blood 판에만 넣은 최적화입니다. F# 판에는 없으므로 아래 배수에는 이 이득도 들어 있습니다.

- `--strict` 는 두 문서를 동시에 파싱하고, 큰 파일 둘은 동시에 읽습니다.
- 원본 바이트가 같은 인자 묶음 `( … )` 은 다시 정규화하지 않고 앞의 id 를 씁니다. 같은 인자가 반복되는 쿼리에서 큽니다.
- 촘촘한 변경에서 두 문서를 통째로 렉싱할 때 본문은 중괄호만 셉니다. 문법은 바뀐 정의를 파싱할 때 검사합니다.
- 렉서는 이름과 구두점을 분기 없이 만들고, 인터너는 16바이트 이하 이름을 아레나를 보지 않고 비교합니다.
- 나눠 렉싱한 토큰을 배열 하나로 이어 붙이지 않고 조각째 씁니다. queries 의 최대 메모리가 101 MiB 에서 77 MiB 로 줄었습니다.
- 내용이 한 줄인 설명은 복사하지 않고 바로 해시합니다.

PGO 는 학습에 쓴 종류의 입력에서만 빨라지고 다른 입력에서는 느려져 쓰지 않습니다.

## 벤치마크

Apple M4 Pro, 2026-12-23. 같은 기기에서 다른 작업이 돌고 있어(부하 평균 22~30) 비교 대상을 번갈아 쟀습니다.
입력 설명은 [최상위 README](../README.md#벤치마크)에 있습니다.

### CLI 전체 실행 (F# 는 Native AOT, 40회 중앙값, 최대 메모리)

"이전" 은 위 최적화를 넣기 전의 Blood 판입니다. Blood 메모리는 토큰 조각을 이어 붙이지 않게 한 뒤 다시 잰 값이고, 시간은 그 전에 잰 값입니다.

| | F# | Blood 이전 | Blood | F# 대비 | F# 메모리 | Blood 메모리 |
|---|---:|---:|---:|---:|---:|---:|
| `--version` (프로세스 시작) | 5.28 ms | 2.28 ms | 2.14 ms | 2.5× | 8.9 MiB | 2.2 MiB |
| github-few | 6.08 ms | 3.21 ms | 2.95 ms | 2.1× | 13.0 MiB | 7.0 MiB |
| github | 8.23 ms | 4.23 ms | 3.86 ms | 2.1× | 18.8 MiB | 11.0 MiB |
| synthetic | 17.25 ms | 7.32 ms | 6.82 ms | 2.5× | 49.4 MiB | 24.8 MiB |
| queries-few | 11.16 ms | 6.61 ms | 5.66 ms | 2.0× | 35.3 MiB | 27.4 MiB |
| queries | 65.60 ms | 30.23 ms | 24.82 ms | 2.6× | 152.8 MiB | 77.4 MiB |
| github `--strict` | 12.75 ms | 6.78 ms | 4.69 ms | 2.7× | 19.3 MiB | 11.2 MiB |
| synthetic `--strict` | 26.96 ms | 13.12 ms | 8.80 ms | 3.1× | 48.3 MiB | 30.6 MiB |
| queries `--strict` | 90.04 ms | 47.96 ms | 27.50 ms | 3.3× | 104.5 MiB | 76.9 MiB |

실행 파일은 F# 4.15 MB, Blood 0.77 MB 입니다. `--strict` 는 두 문서를 동시에 들고 있어 이전보다 메모리를 19~34% 더 씁니다.

### 인프로세스 (Blood 이전 → 지금, 번갈아 2회의 최솟값)

| | 렉서 | 파싱 | 전체 diff | 증분 diff |
|---|---:|---:|---:|---:|
| github-few | 0.469 → 0.534 ms | 1.75 → 1.41 ms | 3.59 → 1.74 ms | 0.210 → 0.205 ms |
| github | 0.479 → 0.498 ms | 1.65 → 1.36 ms | 3.52 → 1.62 ms | 1.07 → 0.94 ms |
| synthetic | 1.97 → 1.79 ms | 4.21 → 3.88 ms | 9.11 → 4.98 ms | 3.14 → 2.88 ms |
| queries-few | 7.24 → 5.73 ms | 17.1 → 11.8 ms | 40.7 → 19.6 ms | 1.49 → 1.37 ms |
| queries | 7.35 → 5.79 ms | 17.3 → 11.8 ms | 40.3 → 20.6 ms | 22.2 → 17.3 ms |

언어 차이만 가늠하려면 같은 알고리즘이던 이전 판의 렉서를 보면 됩니다. F#(데워진 JIT)보다 1.2배 빨랐습니다.

### 다시 재기

```sh
# 저장소 최상위에서
dotnet publish src/GraphDiff.Cli -c Release -r osx-arm64 -p:PublishAot=true -o /tmp/graphdiff/fsharp
dotnet run -c Release --project bench/GraphDiff.Bench -- dump /tmp/graphdiff/data
(cd blood && blood build graphdiff.main -o /tmp/graphdiff/graphdiff-blood && blood build graphdiff_bench.main -o /tmp/graphdiff/bench-blood)

scripts/bench-cli.py /tmp/graphdiff/data 60 fsharp=/tmp/graphdiff/fsharp/graphdiff blood=/tmp/graphdiff/graphdiff-blood
/tmp/graphdiff/bench-blood /tmp/graphdiff/data
dotnet run -c Release --project bench/GraphDiff.Bench -- profile github-few
scripts/compare-blood.py /tmp/graphdiff/fsharp/graphdiff /tmp/graphdiff/graphdiff-blood /tmp/graphdiff/data 30   # 출력이 같은지
```
