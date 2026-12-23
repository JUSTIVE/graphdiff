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

## 벤치마크

Apple M4 Pro, 2026-12-23. 같은 기기에서 다른 작업이 돌고 있어(부하 평균 7~20) 두 판을 번갈아 쟀습니다.
입력 설명은 [최상위 README](../README.md#벤치마크)에 있습니다.

### CLI 전체 실행 (F# 는 Native AOT, 60회 중앙값, 최대 메모리)

| | F# | Blood | 배수 | F# 메모리 | Blood 메모리 |
|---|---:|---:|---:|---:|---:|
| `--version` (프로세스 시작) | 5.15 ms | 2.25 ms | 2.3× | 8.9 MiB | 2.1 MiB |
| github-few | 6.48 ms | 3.35 ms | 1.9× | 13.0 MiB | 7.0 MiB |
| github | 10.07 ms | 4.97 ms | 2.0× | 18.8 MiB | 11.6 MiB |
| synthetic | 18.67 ms | 8.05 ms | 2.3× | 49.5 MiB | 30.4 MiB |
| queries-few | 12.34 ms | 7.66 ms | 1.6× | 35.4 MiB | 27.4 MiB |
| queries | 68.08 ms | 34.01 ms | 2.0× | 152.8 MiB | 101.4 MiB |
| github `--strict` | 13.02 ms | 6.90 ms | 1.9× | 19.3 MiB | 8.7 MiB |
| synthetic `--strict` | 29.95 ms | 14.71 ms | 2.0× | 48.3 MiB | 22.9 MiB |
| queries `--strict` | 96.03 ms | 50.36 ms | 1.9× | 104.5 MiB | 64.6 MiB |

실행 파일은 F# 4.15 MB, Blood 0.75 MB 입니다.

### 인프로세스 (F# 는 데워진 JIT, 번갈아 3회의 최솟값)

| | 렉서 F# / Blood | 전체 diff F# / Blood | 증분 diff F# / Blood |
|---|---:|---:|---:|
| github-few | 0.566 / 0.459 ms (1.2×) | 5.02 / 3.38 ms (1.5×) | 0.571 / 0.197 ms (2.9×) |
| github | 0.567 / 0.466 ms (1.2×) | 5.45 / 3.44 ms (1.6×) | 1.79 / 1.02 ms (1.8×) |
| synthetic | 2.36 / 1.90 ms (1.2×) | 15.2 / 8.88 ms (1.7×) | 5.20 / 2.88 ms (1.8×) |
| queries-few | 8.77 / 7.08 ms (1.2×) | 50.6 / 39.7 ms (1.3×) | 3.45 / 1.45 ms (2.4×) |
| queries | 8.75 / 7.11 ms (1.2×) | 51.4 / 38.6 ms (1.3×) | 33.4 / 21.0 ms (1.6×) |

순수 계산인 렉서는 1.2배 차이입니다. 최상위 README 의 F# 증분 숫자는 다른 때 `bench ab` 로 잰 것이라 이 표와
다릅니다(github-few 0.275 ms, queries-few 2.01 ms). 그 숫자와 견주면 증분 diff 의 차이는 1.4~2.1배입니다.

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
