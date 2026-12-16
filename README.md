# graphdiff

SIMD 와 bit packing 으로 만든 GraphQL SDL·쿼리 diff 도구입니다. 두 스키마(또는 두 실행 문서)를 비교해
변경마다 **breaking / dangerous / safe** 를 매기고, CI 에서 깨지는 변경을 막는 데 씁니다.

- `GraphDiff.Core`: 렉서·파서·diff 라이브러리. CLI 와 분리돼 있어 다른 .NET 프로그램(F#·C#)에 그대로 붙습니다.
- `graphdiff`: Core 위의 얇은 CLI.

```
$ graphdiff schema old.graphql new.graphql
Breaking changes (5)
  ✖ Location 'OBJECT' was removed from directive '@auth'
  ✖ Required input field 'CreateUser.password: String!' was added
  ✖ Required argument 'Query.users.after: String!' was added
  ✖ Enum value 'Role.GUEST' was removed
  ✖ Field 'User.email' changed type from 'String!' to 'String'

Dangerous changes (3)
  ⚠ Default value of 'Query.users.first' changed from 10 to 20
  ⚠ Enum value 'Role.MEMBER' was added; clients that switch over all values may not handle it
  ⚠ Member 'Post' was added to union 'SearchResult'

Safe changes (6)
  ✔ Directive '@auth' is now repeatable
  ✔ Type 'Post' (object type) was added
  ✔ Field 'Query.legacy' was deprecated
  ✔ Field 'Query.search: [SearchResult!]!' was added
  ✔ Optional argument 'Query.user.locale: String' was added
  ✔ Field 'User.name' changed type from 'String' to 'String!'

5 breaking, 3 dangerous, 6 safe
```

## 빌드

.NET SDK 11 이 필요합니다.

```sh
dotnet build -c Release
dotnet test
dotnet run -c Release --project src/GraphDiff.Cli -- schema old.graphql new.graphql
```

## CLI

```
graphdiff schema <old> <new> [options]   두 SDL 스키마 비교
graphdiff query  <old> <new> [options]   두 실행 문서(query·mutation·subscription·fragment) 비교
graphdiff stats  <file> [-n N] [--query] 렉싱·파싱 처리량 측정
```

| 옵션 | 뜻 |
|---|---|
| `-f, --format text\|json\|markdown` | 출력 형식(기본 text). markdown 은 PR 댓글에 바로 붙일 수 있는 표입니다. |
| `--fail-on breaking\|dangerous\|safe\|never` | 이 단계 이상의 변경이 있으면 종료 코드 1(기본 breaking) |
| `--no-color` | 색 끄기(`NO_COLOR` 환경 변수도 따름) |
| `--strict` | 두 문서를 통째로 파싱해 모든 문법 오류를 알림(기본은 두 문서에서 똑같은 정의의 본문을 건너뜀, 아래 한계 참고) |

`<old>`·`<new>` 중 하나는 `-` 로 표준 입력을 읽을 수 있습니다. git 의 이전 판과 비교하려면:

```sh
git show main:schema.graphql | graphdiff schema - schema.graphql
```

종료 코드: `0` 통과, `1` 기준 이상 변경 있음, `2` 사용법·문법·파일 오류.
문법 오류는 `파일:줄:열: 메시지` 로 표준 오류에 찍힙니다.

## 라이브러리

```fsharp
open GraphDiff

let result = GraphQLDiff.DiffSchemas(oldSdl, newSdl)   // string, ReadOnlySpan<byte>, Source 를 받습니다
if result.HasBreakingChanges then
    for c in result.Changes do
        printfn "%A %s %s" c.Severity c.Path c.Message
```

```csharp
var result = GraphQLDiff.DiffQueries(File.ReadAllBytes("a.graphql"), File.ReadAllBytes("b.graphql"));
Console.WriteLine($"{result.BreakingCount} breaking");
```

낮은 수준이 필요하면 `GraphDiff.Core` 의 `Lexer`, `SchemaParser`, `QueryParser`, `SchemaDiff`, `QueryDiff` 를 직접 씁니다.
두 문서를 diff 하려면 같은 `Interner` 로 파싱해야 합니다(이름을 int id 로 비교하기 때문입니다).

## 설계

```
bytes ──▶ Source(공백 패딩) ──▶ SIMD 렉서 ──▶ uint64[] 토큰 ──▶ 파서 ──▶ 연속 struct 배열 ──▶ merge-join diff

스키마 diff(증분):
old ─┬─ 조각마다 동시에 렉싱·훑기 ─┐                         ┌─ 바뀐 정의만 파싱 ─┐
     │                              ├─ 정의 묶음 memcmp ─────┤                    ├─ diff
new ─┴─ 조각마다 동시에 렉싱·훑기 ─┘                         └─ 바뀐 정의만 파싱 ─┘
```

### 1. SIMD 렉서 (`Lexer.fs`)

simdjson 의 1단계처럼 입력을 64바이트 블록으로 나눠 두 비트마스크를 만듭니다.

- `ws`: 공백 문자(`' '`, `\t`, `\n`, `\r`, `,`). GraphQL 에서 쉼표는 공백입니다.
- `name`: 이름 문자 `[A-Za-z0-9_]`. 알파벳은 `(c | 0x20) - 'a' < 26` 부호 없는 비교 한 번으로 가립니다.

다음 토큰 시작은 `tzcnt(~ws >> off)`, 이름 끝은 `tzcnt(~name >> off)` 한 번으로 찾으므로 공백과 이름을
바이트 단위로 돌지 않습니다. 문자열·블록 문자열·주석은 상태가 있어 마스크 대신 64바이트씩 벡터 비교로
다음 특수 문자(`"`, `\`, 줄바꿈)까지 건너뜁니다.

- **x86 (AVX2)**: 32바이트 벡터 두 개 + `vpmovmskb`.
- **ARM64 (NEON)**: NEON 에는 movemask 가 없어 .NET 의 `ExtractMostSignificantBits` 가 여러 명령으로 흉내 냅니다.
  그래서 simdjson 처럼 바이트마다 비트 가중치(1,2,4..128)를 AND 하고 `addp` 세 번으로 64바이트를 한꺼번에
  64비트 마스크로 접습니다. "맞는 바이트가 있는가" 는 `umaxp` 한 번으로 먼저 거릅니다.
- **경계 검사 없음**: `Source` 는 입력 뒤에 공백 128바이트를 덧대 둡니다. 공백은 어떤 토큰도 잇지 않으므로
  블록이 입력 끝을 넘어 읽어도 결과가 같고, 루프 안에서 끝 검사를 하지 않습니다.

같은 결과를 내는 바이트 단위 레퍼런스(`tokenizeScalar`)가 있어, 하드웨어 가속이 없을 때 쓰고 테스트에서
무작위 입력 2만여 개로 두 경로의 토큰·오류 위치가 같은지 비교합니다.

### 2. Bit packing

| 무엇 | 담는 곳 | 배치 |
|---|---|---|
| 토큰 | `uint64` | `kind:8 \| length:24 \| start:32`. 토큰 배열이 참조 없는 `uint64[]` 라 GC 가 훑을 게 없고 캐시 줄 하나에 8개가 들어갑니다. 배열은 `ArrayPool` 에서 빌립니다. |
| 타입 참조 `[[Int!]]!` | `uint64` | `non-null 비트:16 \| 리스트 깊이:4 \| 이름 id:32`. 호환성 규칙이 비트 연산 한 줄입니다. 출력 위치는 `old & ~new == 0`(non-null 을 빼지 않음), 입력 위치는 `new & ~old == 0`(non-null 을 더하지 않음). |
| 디렉티브 위치 19종 | `uint32` | 위치마다 비트 하나. 사라진 위치는 `old & ~new`. |
| 쿼리 diff 키 | `uint64` | `선택 종류:2 \| 응답 키 id:32 \| 순번:30`. 한 번 정렬하면 같은 키끼리 붙고 같은 키가 여러 번 나와도 순서가 유지됩니다. |
| 인터너 엔트리 | `uint64` | `length:32 \| arena offset:32` |

### 3. 파서와 문서 모델 (`Schema.fs`, `Query.fs`)

토큰 배열 위의 재귀 하강 파서입니다. 결과는 객체 그래프가 아니라 struct 배열 몇 개입니다.

- 타입·필드·인자·enum 값은 각각 연속 배열에 담고, 타입은 (시작, 개수) 범위만 듭니다. `extend` 로 범위가
  여럿이 될 때만 끝에서 한데 모읍니다.
- 이름은 모두 인터너 id(int)입니다. 키워드는 인터너에 미리 넣어 고정 id 를 주므로 키워드 비교가 정수 비교입니다.
- 기본값·인자·디렉티브는 토큰을 정규화한 바이트(쉼표·공백·주석 제거)로 인터닝합니다. `{a: 1, b: [1, 2]}` 와
  `{ a:1 b:[1 2] }` 가 같은 id 가 되어 비교가 int 비교 한 번입니다.
- 설명은 바뀌었는지만 알면 되므로 인터너에 복사하지 않고 **64비트 해시** 하나로 담습니다(블록 문자열은 명세대로
  들여쓰기를 걷어낸 값으로 해시). 설명이 스키마 바이트의 대부분이라 할당이 크게 줄어듭니다.
- 쿼리의 선택 트리는 `FirstChild`·`NextSibling` 인덱스로 이은 배열 하나입니다.

### 4. Diff (`SchemaDiff.fs`, `QueryDiff.fs`)

- 타입 찾기: 이름 id → 인덱스 배열 하나(해시 없음).
- 멤버·인자·인터페이스·유니온 멤버: 파싱 때 id 순으로 정렬해 두었으므로 merge-join 한 번, `O(n)`.
- 쿼리 선택 집합: 위 64비트 키로 정렬한 뒤 merge-join. 집합마다 배열을 만들지 않고 공용 스택에 구간을 쌓았다 내립니다.

### 5. 증분 diff (`Skim.fs`, `Incremental.fs`, `SchemaIncremental.fs`, `QueryIncremental.fs`)

실제 스키마·쿼리 두 판은 정의 대부분이 그대로입니다. 그래서 `GraphQLDiff.DiffSchemas`·`DiffQueries`(CLI 포함)는
두 문서를 통째로 파싱하지 않습니다. 엔진(`Incremental.fs`)은 공용이고, 스키마·쿼리는 각자 훑기·파싱·remap·diff
만 꽂아 씁니다.

정의 묶음 단위:

- 스키마: 타입과 그 `extend`, 디렉티브. `schema` 정의는 항상 파싱합니다.
- 쿼리: 이름 있는 연산, 프래그먼트(이름 공간은 따로). 익명 연산은 문서 안 순서로 짝지으므로, 일부를 건너뛰면
  순번(`(anonymous query #3)`)이 어긋나서 항상 파싱합니다.

1. **훑기(skim)**: 렉싱한 뒤 파서와 같은 문법을 따라가되 아무것도 만들지 않고(인터닝·구조체·설명 해시 없음)
   최상위 정의의 토큰·바이트 경계와 열쇠(이름 해시)만 모읍니다. 문법 오류는 파서와 같은 메시지·위치로 냅니다.
2. **비교**: 같은 대상(타입과 그 `extend`, 디렉티브)을 가리키는 정의 묶음끼리 원본 바이트를 벡터화된 memcmp 로
   비교합니다. 묶음은 uint64 키 전용 열린 주소법 테이블로 찾습니다.
3. **바뀐 것만 파싱**: 바이트가 다른 묶음만 파싱해 diff 합니다. 바이트가 같으면 뜻도 같으니 건너뛰어도 결과가
   같고, 바이트가 달라도 뜻이 같을 수 있는 경우(들여쓰기만 바뀐 설명 등)는 파싱해 비교하므로 역시 같습니다.

**머리 모드(구조 스캔)**: old 는 끝까지 렉싱하지 않습니다. 렉서의 머리 모드는 정의의 머리(설명·키워드·이름·
implements·디렉티브·변수)만 토큰으로 만들고, 괄호 밖 맨 바깥 `{ … }` 본문은 SIMD 로 `{` `}` `"` `#` 만 64바이트씩
찾아 깊이·문자열·주석만 따라가며 짝 맞는 `}` 까지 건너뛴 뒤 `Body` 토큰 하나로 둡니다. 훑기는 `Body` 를 본문
하나로 받아들이므로 정의 경계와 키를 그대로 얻습니다. 파싱이 필요한 정의만 나중에 통째로 렉싱합니다.
쿼리처럼 본문이 토큰으로 빽빽한 문서에서 이득이 큽니다.

**new 를 old 에 맞추기**: new 도 끝까지 렉싱하지 않습니다. new 는 old 의 세그먼트(정의 하나 + 뒤따르는 공백·주석)에 앞에서부터 맞춰 나갑니다.
old 는 머리 모드로 경계만 얻으면 됩니다.

- 벡터화된 `CommonPrefixLength` 한 번으로 어디까지 같은지 재고, 그 안에 통째로 든 세그먼트를 한꺼번에 받아들입니다.
- 어긋나면 그 뒤 줄 시작마다 세그먼트 앞 32바이트 해시 색인(처음 어긋날 때 만듦)으로 다음에 맞는 old 세그먼트를
  찾고, 그 사이 바뀐 구간만 렉싱·훑기합니다.
- 옳은 이유: 세그먼트는 렉서가 중립 상태(문자열·주석 밖, 정의 사이)에서 시작하는 자리입니다. 중립 자리부터
  old 세그먼트와 바이트가 같으면 렉싱 결과도 같고 끝에서도 중립입니다(끝 바이트가 공백이라 뒤 토큰과 붙지 않음).
  바뀐 구간은 렉싱·훑기가 경계에서 오류 없이 끝나야만 받아들이므로 경계가 블록 문자열 안에 떨어지는 경우는 걸러집니다.
- 맞춘 정의는 old 정의와 같다는 걸 이미 알아서 묶음 비교 때 memcmp 를 다시 하지 않고, 파싱이 필요해지면
  (같은 묶음의 `extend` 가 바뀐 경우 등) 그 정의만 따로 렉싱합니다.
- 바뀐 바이트가 new 의 20% 를 넘거나, 앞부분 64 KB 이후 바뀐 비율이 그만큼이면 일찍 포기합니다. 그만큼 촘촘하게
  바뀌었으면 바뀐 정의를 어차피 거의 다 렉싱해야 하므로, 두 문서를 통째로 동시에 렉싱하는 쪽으로 넘어갑니다.
- 바뀐 정의가 문서의 1/4 을 넘으면 정의마다 따로 렉싱하지 않고 문서 전체를 조각 병렬로 한 번에 렉싱해 붙입니다.
- 머리 모드에서 어떤 오류든 나면 원래 렉서·훑기 경로로 다시 해서 원래 오류 메시지를 냅니다.

병렬화:

- **조각 추측 병렬화**: 큰 문서는 맨 앞 칸 `}` 줄 바로 뒤를 경계 후보로 잡아 조각마다 동시에 렉싱·훑기를
  합니다. 경계가 블록 문자열 안이거나 정의 가운데였다면 앞 조각이 반드시 "끝나지 않은 문자열/정의" 오류를
  내므로, 그때는 처음부터 순차로 다시 합니다. 앞 조각이 오류 없이 끝났다면 그 경계는 문자열 밖, 정의 사이입니다.
- **old·new 동시 준비·파싱**: 두 문서는 서로 다른 스레드에서 준비하고, 바뀐 부분이 크면 따로 인터너를 써서
  동시에 파싱한 뒤 new 쪽 id 를 old 인터너로 옮깁니다(id 가 바뀐 만큼 범위마다 다시 정렬).

테스트는 무작위 변형 스키마 9천 쌍, 쿼리 6천 쌍, GitHub 스키마와 경계 사례들을 증분·전체 두 경로로 비교해
변경 목록과 오류가 같은지 봅니다. 머리 모드는 아래 한계대로 바이트가 같은 정의의 본문을 검사하지 않으므로,
전체 diff 가 오류일 때만(그리고 두 문서 모두 그 오류가 있을 때만) 결과가 달라도 됩니다. 머리 모드가 실패해 조용히
전체 경로로 넘어가 버리면 이 테스트들이 머리 모드를 검증하지 못하므로, 올바른 입력에서는 머리 모드가 실제로
쓰였는지도 따로 확인합니다. 이때 조각 크기를 48바이트로, 병렬 기준을 0 으로 강제해 모든 병렬·추측 실패
경로를 함께 탑니다. 맞추기는 켬·끔·아주 일찍 포기의 세 설정으로도 돌립니다. 무작위 생성기에는 인자 값 블록 문자열 안에 맨 앞 칸 `}` 줄을 넣어, 경계 추측이 문자열
안에 떨어지는 경우도 만듭니다. `bench check` 는 벤치 입력 전부에서 두 경로가 같은지 확인합니다.

## 변경 분류

스키마(서버가 바뀔 때 기존 클라이언트 기준):

| 변경 | 심각도 |
|---|---|
| 타입·필드·인자·입력 필드·enum 값·유니온 멤버·디렉티브·디렉티브 위치 제거, 타입 종류 변경 | breaking |
| 필수(non-null, 기본값 없음) 인자·입력 필드 추가 | breaking |
| 출력 타입에서 non-null 제거, 입력 타입에서 non-null 추가, 이름·리스트 깊이 변경 | breaking |
| 루트 연산 타입 변경·제거, 인터페이스 구현 제거, repeatable 해제 | breaking |
| enum 값·유니온 멤버·인터페이스 구현 추가, 기본값 변경, 붙은 디렉티브 변경 | dangerous |
| 타입·필드·선택 인자 추가, 출력 non-null 추가, 입력 non-null 제거, 설명·deprecation 변경 | safe |

쿼리(연산을 바꿀 때 그 응답·변수를 쓰는 쪽 기준):

| 변경 | 심각도 |
|---|---|
| 선택·연산·프래그먼트 제거, 같은 응답 키가 다른 필드를 가리킴, 연산 종류·프래그먼트 타입 조건 변경, 필수 변수 추가, 변수 타입 조임 | breaking |
| 필드 인자·디렉티브 변경, 변수 기본값 변경, 변수 제거 | dangerous |
| 선택·연산·프래그먼트·선택 변수 추가, 변수 타입 느슨해짐 | safe |

## 벤치마크

모든 숫자는 Apple M4 Pro(ARM64, NEON), .NET 11.0.1 에서 쟀습니다. 렉서·파서·diff 는 BenchmarkDotNet 0.15.8
기본 잡, CLI 는 hyperfine 20회입니다. 비교 대상은 .NET 의 대표 파서 둘(HotChocolate.Language 16.8.2,
GraphQL-Parser 9.5.1)과 JS 의 대표 스키마 diff 도구 graphql-inspector 입니다. 비교 대상도 가장 빠른 설정으로
맞췄습니다(HotChocolate 는 위치 기록 끄고 필드 수 제한 해제, GraphQL-Parser 는 주석·위치 무시).

입력:

- **github**: GitHub 공개 GraphQL 스키마 1.45 MiB. 설명(블록 문자열)이 바이트 대부분입니다. `-new` 는 필드 50개마다 `!` 를 바꾸고 200개마다 이름을 바꾼 판입니다.
- **github-few**: 같은 스키마에서 필드 1000개마다 `!` 를 바꾸고 5000개마다 이름을 바꾼 판(변경 9건). 실제 PR 에 가까운 경우입니다.
- **synthetic**: 생성한 스키마 2.8 MiB, 타입 5천 개. 짧은 토큰이 빽빽합니다.
- **queries**: 생성한 실행 문서 10.6 MiB, 연산 3천 개, 선택 48만 개.

### 렉서 (바이트 → 토큰)

| | github | synthetic |
|---|---:|---:|
| **GraphDiff SIMD** | **0.58 ms** (2.4 GiB/s) | **2.44 ms** (1.1 GiB/s) |
| GraphDiff 스칼라 | 0.80 ms | 2.39 ms |
| HotChocolate `Utf8GraphQLReader` | 2.37 ms (4.1×) | 5.15 ms (2.1×) |
| GraphQL-Parser `Lexer` | 7.32 ms (12.6×) | 15.21 ms (6.2×) |

GraphDiff 렉서는 할당이 없습니다(토큰 배열은 풀에서 빌림). SIMD 이득은 공백·들여쓰기·설명·주석이 많은 실제
스키마에서 큽니다. 평균 토큰이 6바이트 남짓인 synthetic 에서는 64바이트 블록을 분류해도 건너뛸 게 적어
스칼라와 비슷합니다.

### 파서 (바이트 → 문서)

| | github | synthetic | queries |
|---|---:|---:|---:|
| **GraphDiff** | **2.60 ms** / 4.7 MB | **6.90 ms** / 16.3 MB | **21.7 ms** / 39.7 MB |
| HotChocolate | 6.63 ms (2.6×) / 6.0 MB | 56.1 ms (8.1×) / 26.4 MB | 235 ms (10.8×) / 116 MB |
| GraphQL-Parser | 9.99 ms (3.8×) / 5.4 MB | 50.4 ms (7.3×) / 20.7 MB | 228 ms (10.5×) / 98 MB |

(시간 / 할당량. GraphDiff 는 입력을 패딩 버퍼로 복사하는 시간까지 포함합니다.)

### Diff

아래는 같은 프로세스에서 경로들을 번갈아 30바퀴 돌린 최솟값입니다(`bench ab`). 측정하는 동안 같은 기기에서
다른 빌드가 돌아 부하가 높았기 때문에(부하 평균 7~70), 경로끼리 같은 조건으로 비교하려고 이렇게 쟀습니다.
Source 를 미리 만들어 둔 상태라 패딩 버퍼 복사는 빠져 있습니다.

| 입력 | 전체 파싱 | 두 문서 통째 렉싱 | old 통째 + 맞추기 | **old 머리 모드 + 맞추기 (기본)** | 찾은 변경 |
|---|---:|---:|---:|---:|---|
| github-few (실제 PR 같은 변경) | 5.46 ms | 0.379 ms | 0.357 ms | **0.275 ms** (19.9×) | 5 breaking, 4 safe |
| queries-few (연산 몇 개만 바뀜) | 52.9 ms | 5.12 ms | 3.90 ms | **2.01 ms** (26.3×) | 23 breaking, 9 dangerous |
| github (촘촘한 변경) | 5.35 ms | **1.28 ms** | 1.40 ms | 1.54 ms | 130 breaking, 87 safe |
| synthetic (거의 모든 타입이 바뀜) | 15.2 ms | **5.56 ms** | 5.94 ms | 6.10 ms | 1101 breaking, 7 dangerous, 1534 safe |
| queries (거의 모든 연산이 바뀜) | 54.6 ms | **32.0 ms** | 33.8 ms | 33.4 ms | 11758 breaking, 2956 dangerous |

변경이 적을수록 기본 경로가 빠르고, 거의 모든 정의가 바뀐 경우에는 머리 모드 준비와 맞추기를 포기하는 비용만큼
(5~20%) 두 문서 통째 렉싱보다 느립니다. 괄호 안 배수는 전체 파싱 대비입니다.

### CLI 전체 실행

스키마(GitHub):

| | github-few | github | 최대 메모리 |
|---|---:|---:|---:|
| **graphdiff (Native AOT, 증분)** | **7.3 ms** | **8.8 ms** | 16 MiB |
| graphdiff (Native AOT, 전체 파싱) | 13.9 ms | 14.1 ms | 19 MiB |
| 프로세스 시작만(`--version`) | 5.5 ms | | 9 MiB |
| graphql-inspector | 497.7 ms (68×) | | 303 MiB |

쿼리(11 MB 실행 문서):

| | queries-few | queries | 최대 메모리 (few / 전체 변경) |
|---|---:|---:|---:|
| **graphdiff (Native AOT, 증분)** | **18.4 ms** | **68.5 ms** | 61 / 152 MiB |
| graphdiff (Native AOT, 전체 파싱) | 79.2 ms | 96.8 ms | 104 / 104 MiB |

거의 모든 연산이 바뀐 쿼리는 old·new 를 동시에 파싱하느라 인터너와 결과 배열을 따로 들어 메모리가 늘어납니다.

CLI 시간의 대부분은 프로세스 시작입니다. 시작을 뺀 일은 github-few 기준 8.4 → 1.8 ms 입니다.
graphql-inspector 와 graphdiff 는 github 입력에서 같은 판정(breaking 130, safe 87)을 냅니다. JIT 판(약 87 ms)은
대부분 런타임 시작이라 CLI 로 쓸 때는 Native AOT 로 퍼블리시하는 것을 권합니다.

```sh
dotnet publish src/GraphDiff.Cli -c Release -r osx-arm64 -p:PublishAot=true -o out   # 3.6 MB 단일 바이너리
```

측정하는 동안 같은 기기에서 다른 빌드가 돌고 있어(부하 평균 6~12) 병렬 경로 숫자는 한가한 기기보다
나쁘게 나왔을 수 있습니다.

### 다시 재기

```sh
scripts/fetch-bench-data.sh                                   # GitHub 스키마 받기
dotnet run -c Release --project bench/GraphDiff.Bench -- --filter '*' --inProcess
dotnet run -c Release --project bench/GraphDiff.Bench -- profile github-few  # 증분 diff 단계별 시간
dotnet run -c Release --project bench/GraphDiff.Bench -- ab queries-few      # 준비 경로들을 번갈아 비교
scripts/compare-inspector.sh                                  # CLI 비교(node, hyperfine 필요)
```

BenchmarkDotNet 0.15.8 은 아직 .NET 11 런타임을 몰라 별도 프로세스 툴체인이 실패하므로 `--inProcess` 로 돌립니다.
결과 머리말의 `DEBUG` 표시는 F# 컴파일러가 Release 에서도 JIT tracking 플래그를 켜서 붙는 것이고, JIT 최적화는
켜져 있습니다(`DebuggableAttribute.IsJITOptimizerDisabled = false`).

## 한계

- 파서는 문법만 검사합니다. 스키마 의미 검증(없는 타입 참조, 인터페이스 필드 누락 등)과 쿼리를 스키마에 대고
  검증하는 일은 하지 않습니다.
- 붙은 디렉티브·기본값은 정규화한 텍스트로 비교합니다. 객체 값의 필드 순서만 바뀌어도 변경으로 잡습니다.
- 설명 비교는 64비트 해시라 이론상 충돌로 설명 변경을 놓칠 수 있습니다(변경 하나당 2⁻⁶⁴).
- 쉼표로 구분한 옛 `implements A, B` 문법은 받지 않습니다(`&` 를 씁니다).
- 토큰 하나는 16 MiB, 입력은 2 GiB 까지입니다.
- 기본 diff(`DiffSchemas`·`DiffQueries`, CLI 기본)는 두 문서에서 바이트가 똑같은 정의의 **본문**을 검사하지 않습니다.
  그런 본문 안의 문법 오류·의미 오류(필드 타입 빠짐, 같은 이름의 필드 두 개 등)는 알리지 않습니다. 정의 머리의 문법
  오류, 끝나지 않은 문자열·본문, 중복 타입 정의·종류가 다른 `extend`, 중복 연산·프래그먼트 이름, 바뀐 정의 안의
  모든 오류는 그대로 알립니다. 전부 검사하려면 CLI 의 `--strict` 나 `DiffSchemasStrict`·`DiffQueriesStrict` 를
  쓰세요(두 문서를 통째로 파싱하며 결과는 같습니다).
