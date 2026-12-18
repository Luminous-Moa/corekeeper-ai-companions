# Core Keeper AI Companions — 기술 아키텍처 심층 해설

> 이 문서는 **Core Keeper AI Companions**가 단순한 LLM 채팅 봇이나 매크로가 아니라, **Unity Netcode 멀티플레이어 엔진 위에서 실제로 살아 움직이는 멀티 에이전트 게임 AI 런타임**으로서 어떤 기술적 난제를 어떻게 해결했는지를 코드 근거와 함께 정리한 문서입니다.
>
> 이 저장소(`mod/` · `bridge/`)에는 테스트·개발 도구를 제외한 **순수 실행 코드 약 264,880줄**이 그대로 공개되어 있습니다:
> - **게임 모드 (C#)**: `mod/Scripts/` **609파일** (순수 로직 **~244,200줄**, 중 **334파일**이 Unity 런타임과 분리된 순수 규칙 코어 `mod/Scripts/Scripts/Core/`)
> - **로컬 브리지 · 설치 · 지식 구축 (Node.js 24 ESM)**: `bridge/` **66개 `.mjs` 모듈** (**~20,670줄**)

---

## 1. 전체 구조 — 판단·계획과 실시간 실행의 완전 분리

게임 캐릭터에 LLM을 직접 붙이면 매 틱마다 API 지연으로 굳어 버리고, 벽·용암·적 앞에서 즉각 반응할 수 없습니다.  
이 프로젝트는 **“무엇을 왜 어떤 순서로 할지”**와 **“지금 이 프레임에 몸을 어떻게 움직일지”**를 물리적으로 분리했습니다.

```text
┌────────────────────────────────────────────────────────────────────────────┐
│  [실시간 실행 층] Core Keeper Mod (C# / Unity ECS + Netcode Thin Client)   │
│  mod/Scripts/Scripts/ (609 .cs, ~244k LOC · Core/ 334 Unity-free files)    │
│  · 단일 프로세스 내 다중 Netcode Thin Client 스폰 & 커스텀 패킷 펌프         │
│  · 공정 시야(AIViewRect) + 관측 타일 전용 A*·굴착·횡단(Cross-Fill)          │
│  · 행동 말단 LLM 호출 0%: 전투·보스·채집·제작·제련·요리·농사·정비 전 영역  │
│  · Windows 내장 winsqlite3.dll 직접 P/Invoke (unsafe 0줄, 스키마 v6 WAL)   │
│  · 불변 구조화 사실 스냅숏 + 4구역 보고 + Galmuri9 11,369글리프 소형 UI     │
└───────────────────────────────┬────────────────────────────────────────────┘
                                │ HTTP JSON (127.0.0.1 루프백 전용, AbortSignal 전파)
                                │ /v1/plan · /v1/health
┌───────────────────────────────▼────────────────────────────────────────────┐
│  [판단·계획 층] Local Bridge (Node.js 24 ESM, 66 .mjs, ~20.7k LOC)         │
│  bridge/Tools/ai-bridge/ · bridge/Tools/knowledge/                         │
│  · Prompt Caching 최적화 앞단 고정 + 3단계 보고·규칙 동적 선별 조립         │
│  · 결정론적 재고·제작 수량 산수 + 한국어↔게임 ID 양방향 단일 계층           │
│  · Node 24 내장 node:sqlite 공유 DB 조회 + 목차형 recall 루프 + 사전 탐색   │
│  · 3중 판단 품질 가드: 역할·약속 검수 / 지난 실패 자동 재확인 / 계획 붙잡기 │
│  · 유저 PC 자가 구축 게임 지식 그래프 (Conf + resources.assets + kgdump)   │
│  · 멀티 백엔드 LLM 호출 층 (구독 CLI + 공식 API SDK + DPAPI 비밀값 격리)   │
└───────────────────────────────┬────────────────────────────────────────────┘
                                │ 사용자 로컬 자격증명 (제작자 중계 서버 없음)
┌───────────────────────────────▼────────────────────────────────────────────┐
│  LLM Backends: claude-cli · codex-cli · @anthropic-ai/sdk · openai         │
│  (+ 선택적 초저지연 보조 판정, 키 미설정 시 무경고 규칙 폴백)               │
└────────────────────────────────────────────────────────────────────────────┘
```

---

## 2. 단일 프로세스 내 멀티 Netcode Thin Client 실제 플레이어 스폰

- **근거 코드**: `mod/Scripts/Scripts/AIPlayerSpikeMod.cs`, `mod/Scripts/Scripts/AIAgents.cs`

### 해결한 난제
보통 게임 모드의 AI 동료는 몬스터/NPC 프리팹을 흉내 내기 때문에 인벤토리·장비·스킬 경험치·제작·상자 상호작용·멀티플레이어 동기화가 반쪽짜리가 됩니다. 그렇다고 두 번째 게임 클라이언트를 띄우면 리소스가 배로 듭니다.

### 구현 방식
1. **게임 내 미사용 Netcode Thin Client 파이프라인 부활**: 호스트 프로세스 안에서 `CreateThinClientWorld`와 게임의 `ThinClientConnectSystem`을 활용해 AI 캐릭터를 **진짜 멀티플레이어 플레이어 엔티티**로 접속시킵니다.
2. **호스트 소켓 충돌 회피 & 커스텀 로컬 패킷 펌프**: 게임 기본 네트워크 드라이버를 재사용하면 호스트의 공유 `PugNetworkInterface`(`127.0.0.1:7777`)가 덮어씌워집니다. 이를 피하기 위해 각 AI 멤버(`claude`, `gpt`, `gemini`, `grok`)마다 독립된 `PugNetworkInterface`(`127.0.0.1:7778+i`)를 생성하고, **Harmony 프리픽스(`NetworkingManager.ServerNetworkUpdate`)로 서버↔씬 클라이언트 간 패킷을 직접 펌프**해 정식 `PlayerConnectRequestRPC` → `StartGameRPC` 핸드셰이크를 통과시킵니다.
3. **서버 측 독립 `CharacterData` 교체 주입**: `StartGameRPC` 역직렬화 시점에 호스트 세이브 대신 월드별 전용 AI 캐릭터 파일(`AIPlayers/<world>/<member>.json`)을 서버 측에서 교체 주입합니다. 가방·장비·스킬·체력·영혼은 60초 주기 및 퇴장 시 호스트 세이브와 완전히 분리되어 영속 저장됩니다.
4. **원거리 청크 시뮬레이션 유지 (`cameraPosition` 주입)**: 매 틱 실제 `ClientInput`(이동·바라보는 방향·조준·주 사용·손 슬롯·`cameraPosition`)을 전송하며, `cameraPosition`을 AI 자기 위치로 갱신합니다. 덕분에 호스트와 수백 칸 떨어져 탐험하거나 채굴해도 AI 주변 청크·몬스터·시설이 실제 플레이어처럼 정상 시뮬레이션됩니다.

---

## 3. 치팅 0% 공정 관측 & 100% 결정론적 실시간 실행 엔진 (C#)

- **근거 코드**: `mod/Scripts/Scripts/Core/` (334파일), `AIViewRect.cs`, `AIWalkStepRules.cs`, `AITunnelSearch.cs`, `AIWayRules.cs`, `AIWayMemory.cs`, `AICombat*.cs`, `AIBossHunt.cs`, `AIMiningData.cs`, `AIBaseArea.cs`, `AIBasePlan*.cs`, `AIStationIntent.cs`, `AIOwedStore.cs`

### 3.1 Unity-free 순수 규칙 코어 분리 (`Core/`, 334파일)
- 이동·탐험·전투·채집·제작·제련·요리·농사·정비·기억·보고 사실 모델의 핵심 규칙을 Unity ECS 런타임과 분리해 순수 C# 코어(`Core/`)로 구축했습니다.
- 행동 말단 선택에는 외부 판단 모델이나 LLM을 **0%** 사용합니다. 상위 LLM이 다단계 계획(예: *"나무 모으기 → 작업대 제작 → 곡괭이 만들기"*)을 내려보내면, C# 실행 엔진이 조건 충족을 직접 관측하고 **LLM 재호출 없이 다음 단계로 즉시 자동 전환**합니다.

### 3.2 공정 시야(`AIViewRect`)와 관측 타일 전용 A* · 굴착 · 횡단
- 게임 내부 전역 길찾기나 맵 데이터를 훔쳐보지 않습니다.
- 호스트 카메라와 동일한 사각형 시야(`AIViewRect`) 안에서 직접 눈으로 본 타일·벽·물·구덩이·용암·적·시설만 여행 지도에 누적하고, **관측된 타일만 사용하는 전용 A* 및 터널 탐색(`AIWalkStepRules`, `AITunnelSearch`, `AIWayRules`)**으로 이동합니다.
- 길이 막히면 곡괭이 채굴력과 벽 내구도를 계산해 벽을 뚫고, 물·구덩이·용암이 가로막으면 보유 바닥/다리 블록으로 메워 건너며(`cross-fill`), 문을 열고 지나간 뒤 닫습니다.
- 화면 밖 상자·용광로도 "마지막으로 직접 본 시점의 내용"으로만 기억하고 실제로 걸어가 열어 다시 확인합니다.

### 3.3 전 영역 결정론적 스크립트 실행 & 다중 AI 공용 기지 협업
- **전투·보스·구조 (`AICombat*.cs`, `AIBossHunt.cs`)**: 1:1·다수전, 근접/원거리 전환, 게임 데이터 기반 동적 보스·광석·도구 사슬 판별(`AIMiningData.cs`, `AIToolPick.cs`), 보스 장판·피해 바닥 회피, 체력 기준 음식/물약 회복 및 후퇴, 호스트·동료가 위험할 때 벽을 뚫고 달려가 돕는 구조 로직.
- **생활·제작 사슬**: 채집(이어 캐기), 상위 작업대·도구 사슬 자동 제작, 용광로 제련, 요리 솥 자동화, 공용 밭 농사(바닥 고르기·씨앗 인출·물 주기·수확), 장비 수리·업그레이드·분해, 수면·소모품 사용.
- **다중 AI 공용 기지 조율 (`AIBaseArea.cs`, `AIBasePlan*.cs`, `AIStationIntent.cs`, `AIOwedStore.cs`)**:
  - 기지 범위 자동 판정, 본 기지·전초기지 관리, 상자 용도 분류 및 공용 재고 공유.
  - 여러 AI가 같은 용광로·작업대·재료에 동시에 몰려 충돌하지 않도록 시설 계획 겹침을 차단(`AIStationIntent`).
  - 기지 벽을 어쩔 수 없이 잠시 팠을 때 복구 부채를 기록해 되메우고(`AIOwedStore`), 레일·공용 시설을 보호합니다.

---

## 4. C# ↔ Node 24 크로스-런타임 공유 SQLite 기억 엔진 (외부 네이티브 번들 0개)

- **근거 코드**: `mod/Scripts/Scripts/Core/AISqlite.cs`, `AIMemSchema.cs`, `AIMemDb.cs`, `bridge/Tools/ai-bridge/memdb.mjs`, `memstore-db.mjs`

### 해결한 난제
Unity Core Keeper ModSDK에는 관리형 SQLite 라이브러리가 없고, 외부 `sqlite3.dll`을 모드 폴더에 함께 넣으면 모드로더가 관리형 어셈블리로 오인해 로드가 깨집니다. Node.js 쪽 역시 네이티브 애드온(`better-sqlite3` 등)을 번들하면 사용자 PC마다 빌드 환경 문제가 생깁니다.

### 구현 방식
1. **C# 측 — Windows 내장 `winsqlite3.dll` 직접 P/Invoke (`unsafe` 0줄)**:
   - `AISqlite.cs`가 Windows에 기본 탑재된 `winsqlite3.dll`을 `unsafe` 코드 없이 순수 UTF-8 `byte[]` 마샬링과 `DllImport`로 직접 바인딩합니다.
   - 전용 라이터 스레드가 월드당 단일 DB 파일(`AIPlayers/<world>/memory.sqlite`, **스키마 v6**, WAL 모드)에 트랜잭션 배치(`write_batches`)로 기록합니다.
   - 테이블·뷰 구조(`AIMemSchema.cs`): `members`, `entities`, `play_sessions`, `events`, `event_entities`, `event_places`, `goal_runs`, `observations`, `observation_items`, `entity_links`, `spatial_cells`, `tile_marks`, `knowledge_grants`, `utterances`, `utterance_exposure`, `utterance_audience`, `catalog_versions/nodes/relations/activations` 및 투영 뷰 `v_chest_current`, `v_stock_current`, `v_station_current`.
2. **Node.js 24 측 — 내장 `node:sqlite` 단일 트랜잭션 경계 공유**:
   - 브리지(`memdb.mjs`, `memstore-db.mjs`)는 외부 네이티브 패키지 없이 Node.js 24 내장 `node:sqlite`로 같은 `memory.sqlite`를 열어, `committed_sequence` 경계 기준으로 일관된 스냅숏을 읽습니다.

---

## 5. 목차 기반 `recall` 루프 · 사전 탐색 · 영속 상태 · 실패 경험 학습

- **근거 코드**: `bridge/Tools/ai-bridge/recall-loop.mjs`, `front.mjs`, `lasting.mjs`, `memquery.mjs`, `mod/Scripts/Scripts/Core/AIWayMemory*.cs`

단순 챗봇처럼 최근 채팅 20줄만 넣으면 10분 전 약속이나 어제 캔 광석 위치도 잊어버리고, 반대로 전체 기록을 다 넣으면 프롬프트가 폭발합니다.

1. **목차 기반 `recall` 루프 (`recall-loop.mjs`)**: 평소에는 가벼운 기억 목차(인덱스)만 상시 제공하고, 과거 사실이 필요할 때 LLM이 시간·횟수 예산 안에서 `{"decision":"recall"}` 질의를 직접 실행해 필요한 레코드만 정밀 조회합니다.
2. **기억 앞단 사전 탐색 (`front.mjs`)**: 호스트 발화(`host_said`) 등 과거 맥락이 필요한 호출에서는 본 판단 전에 관련 검색어를 생성·선행 조회해 기억 결과 블록을 미리 주입합니다.
3. **세션 간 영속 상태 (`lasting.mjs`)**: 게임을 껐다 켜도 유지되어야 하는 월드의 큰 방향(`direction`), 각 AI의 역할·약속(`standing`), 진행 중인 프로젝트(`project`)를 별도 관리해 매 판단에 포함합니다.
4. **실패 경험 학습 (`AIWayMemory*.cs`)**: "곡괭이가 약해서 막힘", "자원을 못 찾음" 같은 실패를 구조화된 원인으로 기록합니다. 조건이 그대로면 헛수고를 반복하지 않고, **더 좋은 도구를 만들거나 새 구역을 발견했을 때** 다시 도전합니다.

---

## 6. 프롬프트 엔지니어링 · 캐시 최적화 · LLM 산수 제거 · 3중 판단 품질 가드

- **근거 코드**: `mod/Scripts/Scripts/Core/AIReport*.cs`, `AIReportFourZone.cs`, `bridge/Tools/ai-bridge/assemble.mjs`, `select.mjs`, `select-brief.mjs`, `select-retrieve.mjs`, `stock.mjs`, `item-names.mjs`, `role-check.mjs`, `fail-recheck.mjs`, `bridge.mjs`

1. **불변 구조화 사실 스냅숏 & 4구역 보고 (`AIReport*.cs`, `AIReportFourZone.cs`)**:
   - 모드는 자유 문자열 대신 불변 구조화 사실 스냅숏(`goal_facts`, `events_facts`, `gear_facts`, `vitals_facts`, `obs_facts`, `world_facts`, `stock`)을 전송합니다.
   - 비동기 보고 전송 중에도 캐릭터는 멈추지 않고 하던 일을 계속하며, 게임 연결이 끊기거나 보고가 폐기되면 **`AbortSignal`을 브리지 하위 LLM 호출까지 전파**해 불필요한 토큰 낭비를 막습니다.
2. **Prompt Caching 최적화 + 3단계 동적 선별 (`select*.mjs`, `assemble.mjs`)**:
   - 변하지 않는 시스템 규칙(`brief.md`)을 프롬프트 앞쪽에 바이트 고정해 Anthropic/OpenAI Prompt Caching 적중률을 극대화합니다.
   - 현재 상황과 무관한 가변 규칙 섹션(`brief-sections.json`, `select-bridge.json`)은 생략해 지연과 토큰 비용을 줄입니다.
3. **LLM 산수 제거 & 단일 이름 변환 계층 (`stock.mjs`, `item-names.mjs`)**:
   - 가방·기지 상자·시설 기준 제작 가능 수량과 부족 재료 계산은 브리지 코드(`stock.mjs`)가 결정론적으로 계산해 정확한 사실로 주입합니다.
   - 한국어 품목명과 게임 내부 `ObjectID` 간 양방향 변환을 단일 계층(`item-names.mjs`)에서 처리해 이름 환각을 원천 차단합니다.
4. **3중 판단 품질 가드**:
   - **역할·약속 검수 (`role-check.mjs`)**: AI가 새 역할이나 약속(`standing`)을 적을 때 별도 검수 모델이 실현 가능성을 판정하고 불가능한 약속이면 같은 턴 안에서 재질의합니다.
   - **지난 실패 자동 재확인 (`fail-recheck.mjs`)**: AI가 과거 실패 기록과 같은 계획을 다시 고르면 실제 실패 근거를 붙여 같은 판단 안에서 한 번 더 확인합니다.
   - **막힌 계획 붙잡기 & 상위 결정권 보존**: 말단 실행 코드가 상위 LLM의 지시를 임의로 버리거나 스킵하지 않고 막힌 지점에 붙잡아 관측 사실·사유를 올려 상위 LLM이 재판단하도록 합니다.

---

## 7. 사용자 PC 자가 구축 게임 지식 그래프 (저작권·빌드 불일치 동시 해결)

- **근거 코드**: `bridge/Tools/ai-bridge-setup/setup/kg-build.mjs`, `bridge/Tools/knowledge/build.mjs`, `assets.mjs`, `names-extra.mjs`, `memcatalog.mjs`, `kg.mjs`

게임 데이터(아이템·레시피·드롭·보스 이름 등)를 배포본에 통째로 담아 배포하면 재배포 소지가 생기고, 게임이 업데이트될 때마다 데이터가 낡아 버립니다.

- **유저 PC 자가 추출 파이프라인**:
  1. 유저가 인게임에서 `/ai kgdump`를 한 번 실행하면 모드가 현재 게임 빌드의 런타임 아이템·레시피·조건 덤프를 생성합니다.
  2. `setup.cmd kg-build`가 Steam `libraryfolders.vdf`·`appmanifest_1621690.acf`를 자동 탐색해 유저 PC의 Core Keeper `Conf` JSON과 **`resources.assets` Unity 바이너리(I2 로컬라이제이션 2,400+ 항목·조건 370+·세트 보너스 70+ 직접 파싱)**를 결합해 **3,300+ 노드 · 9,600+ 엣지 게임 지식 그래프**를 로컬 구축합니다.
  3. 이어서 `names-extra.mjs`가 `resources.assets`에서 보스·코어 등 추가 한글 이름을 빌드별 폴더(`knowledge/<build>/names-extra.json`)에 **임시 파일 → `renameSync` 원자적 교체**로 추출합니다(실패·손상 JSON 시에도 전체 그래프가 죽지 않도록 `try/catch` 격리).
  4. 마지막으로 `memcatalog.mjs`가 게임 `AIMemDb`용 불변 해시(`file_sha256`) 카탈로그 패키지를 생성하며, 동일 그래프 재구축 시 바이트·SHA-256 불변성을 유지합니다.

---

## 8. 멀티 백엔드 통합 LLM 층 · 로컬 보안 모델 · 커스텀 한글 비트맵 UI

- **멀티 백엔드 통합 호출 (`bridge/Tools/ai-bridge/llm/`, `preflight.mjs`)**:
  - 구독 CLI(`claude-cli`, `codex-cli`)와 공식 API SDK(`@anthropic-ai/sdk`, `openai`)를 단일 인터페이스로 추상화해, 캐릭터(4명)와 보조 역할(`role:front`, `role:roleCheck`)별로 백엔드·모델·추론 강도를 개별 배정할 수 있습니다.
  - `preflight.mjs`가 실행 파일·로그인·상태를 사전 점검하고, 일시 타임아웃 시 쿨다운 기반 자동 재확인으로 영구 장애를 방지합니다.
- **제로-중계 로컬 보안 모델 (`bridge.mjs`, `llm/secrets.mjs`, `setup/secrets-cmd.mjs`)**:
  - 브리지 HTTP 서버는 `127.0.0.1` 루프백에만 바인딩되며 `Host` 화이트리스트, `Origin` 헤더 차단(`403`), `Content-Type: application/json` 강제(`415`) 가드를 적용합니다.
  - CLI 로그인 토큰과 API 키는 Windows **DPAPI**로 암호화해 `%LOCALAPPDATA%\CoreKeeperAIBridge\secrets.dat`에 격리 저장하며, 에이전트 자동 설치 중에도 **터미널 게이트**로 에이전트가 로그인·키 입력 명령을 대신 실행하거나 비밀 파일을 읽지 못하도록 구조적으로 차단합니다.
- **11,369글리프 인게임 소형 한글 비트맵 UI (`AIChatScreenLayer.cs`, `AICompactFontData.cs`, `AIInfoPanel.cs`)**:
  - 기본 게임 채팅이 화면을 크게 가리는 문제를 해결하기 위해, Galmuri9 기반 **11,369글리프 커스텀 비트맵 폰트**를 Unity IMGUI 위에 직접 렌더링하는 전용 소형 한글 AI 채팅 레이어와 실시간 AI 상태·스킬·장비 패널을 구현했습니다.
