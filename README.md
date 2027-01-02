# Core Keeper AI Companions

Core Keeper 게임 속에서 **Claude, ChatGPT 같은 AI가 실제 플레이어 캐릭터(몸)를 갖고**, 채팅으로 자연스럽게 대화하고 기억하며 함께 탐험·전투·생활하는 동료 모드입니다.

> 현재 **한국어 · Windows 64-bit(x64) · Node.js 24 이상**을 지원하는 초기 데모 버전(`0.4.0-demo`)입니다.

---

## 빠른 설치 — Claude Code · Codex로 한 줄 설정

창작마당 구독 후 간단한 초기 설정이 한 번 필요합니다. 어차피 이 모드를 사용하려면 **Claude나 ChatGPT 구독**(또는 API 키)이 필요한데, 해당 서비스를 구독 중이라면 **Claude Code나 Codex에 아래 한 문장만 붙여 넣어 설정을 전부 맡길 수 있습니다.**

```text
https://github.com/Luminous-Moa/corekeeper-ai-companions 링크를 보고 INSTALL.md 순서대로 설치해 줘.
```

- 초기화·포트 설정·게임 지식 구축까지 **AI가 순서대로 전부 대신 설정**해 줍니다. *(필요한 브리지 파일도 창작마당 모드에 함께 포함되어 스팀에서 자동으로 같이 업데이트됩니다.)*
- 설치가 끝나면 **상세한 이용 방법과 필수 안내사항도 Claude Code / Codex가 바로 정리해 주며**, 이후 모드 관련 질문이나 설정 변경·문제 해결도 그대로 물어보시면 됩니다.
- 사용자가 직접 하는 일은 딱 3가지뿐입니다:
  1. AI가 알려 주는 명령어로 **계정 로그인(또는 API 키 입력) 한 번** *(Node.js 24 미만이면 설치 명령어 한 줄 포함)*
  2. 게임 모드 화면에서 **모드 켜기 (`Skip Safety Checks` 허용)**
  3. 플레이하는 동안 **브리지 창(`start-bridge.cmd`) 켜 두기** *(이후 업데이트는 스팀이 모드와 브리지를 함께 자동 갱신)*
- **스팀 창작마당 (모드 + 브리지 동봉, 자동 업데이트 권장)**: [Core Keeper AI Companions [KR Only]](https://steamcommunity.com/sharedfiles/filedetails/?id=3857687446) *(구독 후 최초 1회 설정 및 플레이 중 로컬 브리지 실행이 필요합니다)*
- 상세 설치 절차서: [INSTALL.md](INSTALL.md)
- 릴리스 다운로드 (수동 설치용 모드 ZIP · 단독 브리지 ZIP): [GitHub Releases](https://github.com/Luminous-Moa/corekeeper-ai-companions/releases)

---

## 시작 전 준비물

- **Core Keeper** (Steam, Windows 64-bit)
- **Node.js 24 이상** (x64)
- **본인의 AI 계정 또는 API 키**
  - **Claude 구독 / ChatGPT 구독 (CLI 로그인)** 또는 **Anthropic / OpenAI / Gemini API 키**
  - *(선택·권장)* 탐험 방향·이동/보스전 경계 판정·실시간 정밀행동에 쓰는 전용 결정모델 키(**`Celeris 1.1 Decision`** 또는 **`Liquid d1.3-ultra`**) — 없어도 기본 모델(`claude-haiku-5-5` / `gpt-6.1-luna` / `gemini-decision`)로 정상 동작하지만, 연결하면 경계 판정이 훨씬 빨라지고 **실시간 정밀행동(`role:precisionTactic`)**까지 활성화됩니다.
  - 구독 한도 또는 API 사용 요금은 본인 계정에 부과됩니다.

---

## 설치 후 바로 대화하기

1. 브리지 창(`start-bridge.cmd`)이 켜진 상태에서 **호스트로 게임 월드에 입장**합니다. *(플레이할 때마다 브리지 창을 먼저 켜 두어야 합니다.)*
2. 게임 채팅에 `/ai claude on` *(또는 `/ai on`으로 기본 Claude 입장)*을 입력해 AI 동료를 들입니다. 최대 4명(`/ai gpt on`, `/ai gemini on`, `/ai grok on`)까지 동시에 부를 수 있으며 3초 카운트다운 뒤 입장합니다(상태 확인: `/ai <이름> status`).
3. 채팅에 **`@클로드 안녕!`**처럼 **`@이름`**(`@클로드`, `@지피티`, `@제미나이`, `@그록`) 또는 **`@모두`** 멘션을 붙여 말을 겁니다.
   - 멘션이 없는 일반 채팅은 AI를 바로 호출하지 않지만, AI가 월드에 있는 동안 들은 내용은 로컬 기록에 저장되어 이후 기억 검색 시 선택한 AI 서비스로 전달될 수 있습니다.
   - 예: `@클로드 구리 좀 캐서 용광로에 구워 줘`, `@클로드 앞으로 기지 농사랑 요리 맡아 줘`, `@모두 같이 탐험 가자`
4. 동료를 내보내려면 `/ai off` *(전원 퇴장)* 또는 `/ai claude off` *(특정 캐릭터만 퇴장)*를 입력합니다.
5. *(권장)* 게임 월드 채팅에서 `/ai kgdump`를 한 번 실행한 뒤 `setup.cmd kg-build`를 실행하면, 내 PC에 설치된 Core Keeper에서 게임 지식과 카탈로그를 직접 구축해 아이템·조합·보스 인식이 더 정확해집니다.
6. 사용법·명령어·AI/모델/포트 변경·오류 해결 등 **모드와 관련해 궁금한 점은 설치를 도운 Claude Code나 Codex에 그대로 물어보시면** 문서와 로컬 브리지 상태를 확인해 바로 답변해 줍니다.

---

## 주요 특징

- **표층·심층 2단 멀티턴 사고 + 경계 판정기 + 실시간 실행의 분리**
  - **표층 사고**가 채팅 멘션·계획 완료/막힘·장비 마모/파손·제련 완료·희귀 발견·전투 종료 및 정기 점검 시 깨어나 당장의 다단계 계획을 세우고, **심층 사고**가 한 발 물러서서 장기 전략·진행 대조·장비 조합·밭 계획·탐험 방향을 정리합니다.
  - **경계 판정기 & 실시간 정밀행동 (결정모델 지원)**: 이동 중 피해 바닥·벽 교착, 보스전 경계 정체, 먼 탐험 방향 선택에서 결정모델(`Celeris 1.1 Decision` / `Liquid d1.3-ultra` 권장, 미설정 시 기본 모델 동작)이 전술 블록을 고르며, 전용 결정모델 연결 시 전투·기동·산개·바닥 괭이질 등 10종 실시간 정밀행동까지 지원합니다.
  - 게임 안의 실시간 실행 엔진(C#)이 이동·**웨이포인트/포털 워프·보트 항해**·벽 뚫기·물/구덩이 메우기·바닥 괭이질·먼 탐험·전투·회복·채집·제작·제련·요리·농사·장비 강화/수리/분해·**핫바 고정**·기지 정리를 매 프레임 처리합니다. AI가 다음 판단을 고민하는 동안에도 캐릭터는 멈추지 않습니다.
- **게임을 껐다 켜도 이어지는 장기 기억 & 실전 체험 지식**
  - 월드마다 전용 기억 저장소(`memory.sqlite`)가 만들어져 캐릭터별 탐험 지도·상자·시설·대화·전투·물건 출처·무덤 회수 경험과 **직접 싸워 본 몬스터·보스 패턴 경험**이 유지됩니다.
  - 필요할 때 AI가 기억 DB를 직접 검색(`recall`)해 원문 근거를 확인하며, 경험이 쌓일수록 보스 소환 정보·패턴 지식·장비 계산기 판단이 단계적으로 정교해집니다.
- **공정한 시야와 공용 기지 중추 협업**
  - 게임 내부 데이터를 훔쳐보지 않고 직접 눈으로 본 타일·적·시설과 동료가 공유한 기지 정보만 바탕으로 길찾기와 계획을 세웁니다.
  - 여러 AI 동료가 **월드 공용 기지 중추(Base Hub)**와 공용 상자·작업대·용광로·밭을 함께 쓰며 재고·농사·원정 가방 여유(잡동사니 스킵)를 조율하고, 본 기지 안에서는 적에게 물러나지 않고 끝까지 지켜냅니다.

---

## 보안 · `Skip Safety Checks` · 데이터 안내

- **`Skip Safety Checks`가 필요한 이유**: Core Keeper ModSDK에서 로컬 HTTP 통신을 허용해 내 PC 안의 로컬 브리지(`127.0.0.1`, 기본 포트 `8331`, `setup.cmd port <번호>`로 변경 가능)와 연결하기 위해 필요합니다.
- **데이터 전송 범위**: **제작자 중계 서버는 사용하지 않습니다.** AI 판단을 위해 게임 상황·대화·기억 일부가 **사용자가 선택한 AI 서비스(Anthropic / OpenAI / Google Gemini, 및 선택적 결정모델·보조 판정 설정 시 Celeris `inference.celeris.ai` / Liquid `api.liquid.ai`)로 직접 전송**됩니다.
- **자격증명·의존성 로컬 보관**: CLI 로그인 정보, API 키, 고정 판 CLI 패키지(`deps/node_modules`)는 사용자 PC의 `%LOCALAPPDATA%\CoreKeeperAIBridge\`에만 저장되며(스팀 창작마당 업데이트 시에도 유지), 외부로 유출하거나 로그·프롬프트에 출력하지 않습니다.
- **창작마당 동봉 파일 투명성**: 스팀 창작마당 모드 폴더에 동봉된 `Tools/`는 실행 파일(`.exe`)이 없는 순수 JavaScript·문서 오픈소스이며, 이 GitHub 저장소의 `bridge/`와 100% 동일합니다. 모드가 브리지를 몰래 자동 실행하지 않으며 사용자가 직접 `start-bridge.cmd`로 켤 때만 로컬(`127.0.0.1`)에서 동작합니다.
- **게임 데이터 정책**: 브리지 배포본에는 완성된 게임 지식 그래프나 추가 이름 추출 파일이 포함되지 않으며(사용자 PC에서 `/ai kgdump` + `setup.cmd kg-build`로 직접 구축), 모드에는 실시간 규칙 실행에 필요한 일부 정적 게임 정보(`AIGameFactsData.cs`)가 포함됩니다.

---

## 이 저장소의 구성

이 저장소는 **사용자 배포에 필요한 파일과 순수 실행 소스만** 담고 있습니다(개발·테스트 전용 도구는 제외되며, 모드 안의 테스트 명령 모듈은 기본 비활성 상태입니다).

- [README.md](README.md) — 소개 및 빠른 시작
- [INSTALL.md](INSTALL.md) — AI 에이전트(Claude Code · Codex) 및 수동 설치 절차서
- [CHANGELOG.md](CHANGELOG.md) — 버전별 변경 이력 및 업데이트 안내
- [ARCHITECTURE.md](ARCHITECTURE.md) — 기술 아키텍처 심층 해설 (구현 원리 · 코드 근거 포함)
- [LICENSE](LICENSE) — 라이선스 및 제3자 폰트 고지
- `mod/` — 모드 실행 소스(C#) *(스팀 창작마당 패키지와 Releases의 `mod` ZIP에는 아래 `bridge/`가 함께 동봉됨)*
- `bridge/` — GitHub Releases의 `CoreKeeperAICompanions-bridge-<버전>-win-x64.zip`과 동일한 로컬 브리지 및 설치 도구 소스(Node.js)

설치 전에 소스코드를 직접 확인하거나 AI 에이전트로 분석해 보실 수 있습니다.

---

## 라이선스 및 제3자 고지

- 본 프로젝트의 자체 코드 및 문서는 [LICENSE](LICENSE) 조건을 따릅니다.
- 인게임 소형 한글 채팅 폰트 데이터(`mod/Scripts/Scripts/AICompactFontData.cs`)는 **Galmuri9** 폰트를 기반으로 하며 **SIL Open Font License 1.1 (OFL-1.1)**을 따릅니다. 요약 고지는 [LICENSE](LICENSE)에, OFL-1.1 전문은 [mod/Scripts/Scripts/AICompactFontData.cs](mod/Scripts/Scripts/AICompactFontData.cs) 상단에 포함되어 있습니다.
- 이 모드는 Pugstorm의 공식 Core Keeper ModSDK를 사용하여 제작된 비공식 커뮤니티 모드입니다.
