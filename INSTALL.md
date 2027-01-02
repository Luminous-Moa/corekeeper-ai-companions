# Core Keeper AI 캐릭터 — 설치 (에이전트용)

사용자가 [GitHub 저장소](https://github.com/Luminous-Moa/corekeeper-ai-companions) 링크를 Claude Code 또는 Codex에 붙여 넣어 설치를 요청하면 이 문서를 순서대로 따른다.
**스팀 창작마당 모드 패키지(`3857687446`)에 브리지(`Tools\ai-bridge`, `Tools\ai-bridge-setup`, `Tools\knowledge`)가 함께 동봉되어 있으므로, 창작마당 구독자는 별도로 브리지 ZIP을 받을 필요가 없다.** 스팀이 모드를 업데이트할 때 모드와 브리지가 항상 같은 버전으로 함께 자동 갱신된다.
직접 수동으로 설치하는 사용자는 아래 `[에이전트]`와 `[사용자에게 넘김]` 단계를 모두 일반 PowerShell 창에서 직접 실행하면 된다.

## 규칙
- 단계마다 **[에이전트]**(에이전트가 실행) 또는 **[사용자에게 넘김]**(사용자가 게임 또는 일반 PowerShell 창에서 직접 실행)이다.
- [사용자에게 넘김] 단계의 명령은 에이전트가 실행하지 않는다. 전할 말(명령 포함)을 사용자에게 그대로 전하고, 사용자가 '끝'이라고 하면 그 단계의 확인을 실행한다.
- 확인이 기대와 다르면 다음 단계로 가지 않고 결과 줄을 사용자에게 보인다.
- 에이전트는 `%LOCALAPPDATA%\CoreKeeperAIBridge\secrets.dat`, `%LOCALAPPDATA%\CoreKeeperAIBridge\codex-home\auth.json`, `%LOCALAPPDATA%\CoreKeeperAIBridge\claude-config\`를 열거나 읽지 않는다. 토큰·키 값을 묻거나 받지 않는다.
- **Windows x64만 지원한다**(ARM Windows, macOS, Linux 안 됨).
- 아래 [에이전트] 단계의 `BRIDGE_DIR`은 2·4단계에서 확인한 `Tools\ai-bridge-setup` 폴더 경로다.
  - 스팀 창작마당 구독자(권장): `<Steam라이브러리>\steamapps\workshop\content\1621690\3857687446\Tools\ai-bridge-setup` (기본 `C:\Program Files (x86)\Steam\steamapps\workshop\content\1621690\3857687446\Tools\ai-bridge-setup`)
  - GitHub 수동 설치자: `<Core Keeper>\CoreKeeper_Data\StreamingAssets\Mods\AIPlayerSpike\Tools\ai-bridge-setup` (또는 단독 브리지 ZIP을 푼 `%LOCALAPPDATA%\CoreKeeperAIBridge\app\Tools\ai-bridge-setup`)
- 아래 [에이전트] 단계의 `SETUP`은 `"<BRIDGE_DIR>\setup.cmd"`다.
  - PowerShell: `& "<BRIDGE_DIR>\setup.cmd"`
  - cmd(또는 셸이 cmd를 부를 때): `"<BRIDGE_DIR>\setup.cmd"`

## 1. 전제 [에이전트]
- 할 일: `node -v`, `node -p process.arch`
- 확인: `v24.` 이상, `x64`
- 안 되면: Node가 없거나 24 미만이면 사용자에게 Node 24 설치를 부탁한다(예: `winget install OpenJS.NodeJS.LTS`). `x64`가 아니면 여기서 멈춘다.

## 2. 모드 넣기 (둘 중 한 가지)

### 스팀 창작마당 구독 (권장 — 브리지 동봉, 자동 동시 업데이트) [사용자에게 넘김]
- 전할 말: "Core Keeper 스팀 창작마당에서 `Core Keeper AI Companions`(ID `3857687446`)를 구독하고 다운로드가 끝나면 알려 주세요."
- 확인 [에이전트]: 스팀 라이브러리(`C:\Program Files (x86)\Steam\steamapps\libraryfolders.vdf` 등)에서 `steamapps\workshop\content\1621690\3857687446` 폴더를 찾아 `ModManifest.json`과 `Tools\ai-bridge-setup\setup.cmd`가 함께 있는지 확인한다. 확인되면 그 `Tools\ai-bridge-setup` 경로를 `BRIDGE_DIR`로 삼고 수동 설치는 건너뛴다.

### GitHub Releases 수동 설치 (창작마당 미사용 시) [에이전트]
- 게임을 종료하고 [GitHub Releases](https://github.com/Luminous-Moa/corekeeper-ai-companions/releases)에서 `CoreKeeperAICompanions-mod-<버전>.zip`을 `…\Core Keeper\CoreKeeper_Data\StreamingAssets\Mods\AIPlayerSpike`에 푼다. 기존 수동 설치본은 먼저 Mods 밖에 백업한다.
- 확인: 그 폴더 바로 아래 `ModManifest.json`에서 `"displayName": "Core Keeper AI Companions"`와 `"skipSafetyChecks": true`를 확인하고, `Tools\ai-bridge-setup\setup.cmd`가 함께 있는지 확인한다. 그 경로를 `BRIDGE_DIR`로 삼는다.

## 3. 게임의 Skip Safety Checks [사용자에게 넘김]
- 전할 말: "게임을 켜서 모드 화면(Mods)에서 Core Keeper AI Companions를 켜고, 외부 통신 허용(Skip Safety Checks) 안내가 나오면 허용해 주세요."
- 확인: 사용자가 '끝'.

## 4. 브리지 확인 및 포트 확인 [에이전트]
- 할 일: 2단계에서 확보한 `BRIDGE_DIR`로 `SETUP help`를 실행해 동봉된 브리지가 정상 인식되는지 확인한다.
  - 참고: 예전 버전에서 `%LOCALAPPDATA%\CoreKeeperAIBridge\app\`에 브리지 ZIP을 따로 받아둔 기존 사용자라면, 그 `app` 폴더는 지우고 창작마당 모드 폴더의 브리지(`BRIDGE_DIR`)로 전환하면 된다(설정·로그인·기억 DB는 `%LOCALAPPDATA%\CoreKeeperAIBridge\`와 게임 월드 폴더에 그대로 유지됨).
  - 참고: 이전 토큰 기반 버전에서 업데이트한 `claude-cli` 사용자는 일반 PowerShell 창에서 `& "<BRIDGE_DIR>\setup.cmd" login claude`를 한 번 다시 실행(예전 `claude_token` 자동 정리)하고 브리지를 재시작해야 한다.
  - 참고: 단독 브리지 ZIP(`CoreKeeperAICompanions-bridge-<버전>-win-x64.zip`)을 별도 폴더에 풀어 쓰는 경우에도 동일한 `setup.cmd` 명령을 사용한다.
  - 참고: 게임 지식 그래프 자료(`knowledge`)는 12단계에서 사용자 PC에서 생성한다. 없어도 물건 이름만으로 동작한다.
- 확인: `SETUP help` → 명령 목록이 나옴.

### 포트 확인 [에이전트]
- `SETUP port`로 현재 포트를 확인한다. 기본값은 8331이다. 다른 프로그램이 8331을 사용 중이면 `SETUP init` 전에 `SETUP port <번호>` 한 줄로 모드와 브리지가 함께 쓸 빈 포트(1~65535)를 설정한다. 예를 들어 `SETUP port 9000`을 실행한다.
- 기본값 복원은 `SETUP port reset`이다. 포트를 바꿨다면 게임을 다시 시작하고 브리지는 11단계에서 켠다.
- 참고: 브리지의 `AI_BRIDGE_PORT` 환경변수나 모드의 `AIPlayers\bridge-port.txt`가 따로 설정돼 있으면 `SETUP port` 값보다 우선한다.

## 5. 설치 [에이전트]
- 할 일: `SETUP init` (설정한 포트에서 브리지가 켜져 있으면 먼저 사용자에게 브리지 창을 끄게 한다)
  - 참고: 스팀 창작마당 경로에서 실행하면 고정 판 CLI·SDK(`node_modules`, 약 0.9GB)는 `%LOCALAPPDATA%\CoreKeeperAIBridge\deps\`에 설치되므로, 이후 스팀이 모드를 자동 업데이트해도 지워지지 않는다.
- 확인: 종료 코드 `0`이고 마지막 줄이 `init 끝.`으로 시작함
- 안 되면: 출력 꼬리를 사용자에게 보인다. npm 설정은 바꾸지 않는다.

## 6. 캐릭터별 AI 및 결정모델 정하기 [에이전트]
- 할 일: 사용자에게 어느 구독(Claude·ChatGPT)을 쓸지, API 방식을 쓸지, 그리고 선택적으로 전용 결정모델 키(`Celeris` 또는 `Liquid`)가 있는지 묻는다(키가 있는지만 묻고 값은 묻지 않는다; 키는 9~10단계에서 사용자가 직접 넣는다). 바꿀 칸만 `SETUP set <대상> <방식> [모델] [강도]`. 모델을 안 주면 그 방식의 기본 모델이 들어간다.
  - 일반 캐릭터·보조 역할(6칸): `claude`, `gpt`, `gemini`, `grok`, `role:front`, `role:roleCheck` → 방식: `claude-cli`, `codex-cli`, `anthropic-api`, `openai-api`, `gemini-api`
  - **결정모델 4역할** (`role:exploreDir`, `role:moveTactic`, `role:bossTactic`, `role:precisionTactic`) — 각 역할이 게임 안에서 수행하는 일(에이전트는 사용자에게 아래 역할을 짧게 설명하고 설정을 돕는다):
    - `role:exploreDir` (**먼 탐험 방향 선택**): 근처에 새 땅이 없을 때 시야 밖 미탐험 구역 중 진출 방향을 선택한다.
    - `role:moveTactic` (**이동 경계 판정기**): 평상시 이동에는 호출하지 않으며, 산성·용암 같은 피해 바닥·벽·우회 거리가 상충해 일반 길찾기만으로 풀리지 않는 이동 교착 시 체력·물약·도구를 보고 `마른 우회 / 짧은 돌파 / 바닥 괭이질 / 벽 파기 / 출구 건너뛰기 / 상위 재계획` 중 하나를 빠르게 선택한다.
    - `role:bossTactic` (**보스전 경계 판정기**): 보스전 외곽 정체·교착·무기 전환 반복 시 `전역 접근 / 바닥 돌파 / 근접 우회 / 원거리 고정 / 우선 표적 정리 / 철수` 중 하나를 선택한다.
    - `role:precisionTactic` (**실시간 정밀행동 — 전용 결정모델 전용, 기본 `celeris-decision`**): 전용 결정모델 키가 연결되어 있을 때만 자동 활성화되며, 표층 AI가 의도를 적으면 전투·기동·산개·소환물 집중·돌파·바닥 괭이질 등 10개 정밀 동작을 ~0.2초대로 실시간 선택한다. **전용 결정모델 키가 없으면 자동으로 비활성화(오류 없음)되므로 일반 LLM으로 바꿀 필요가 없다.**
  - **결정모델 역할 권장 설정 (환경별 규칙)**:
    - **전용 결정모델 키가 있을 때 (권장)**: 가장 저렴하고 빠르며 성능이 좋은 **`celeris-decision`** (`celeris-1.1-decision`, 10단계의 `celeris` 키 공용 재사용) 또는 **`liquid-decision`** (`d1.3-ultra`, 9단계 `key liquid`) 둘 중 하나를 위 4역할에 설정한다.
      - 예(Celeris 결정모델): `SETUP set role:exploreDir celeris-decision`, `SETUP set role:moveTactic celeris-decision`, `SETUP set role:bossTactic celeris-decision` *(참고: `role:precisionTactic`은 기본값이 이미 `celeris-decision`)*
      - 예(Liquid 결정모델): `SETUP set role:exploreDir liquid-decision`, `SETUP set role:moveTactic liquid-decision`, `SETUP set role:bossTactic liquid-decision`, `SETUP set role:precisionTactic liquid-decision`
    - **전용 결정모델 키가 없을 때 (사용 중인 주 AI 백엔드에 맞춰 앞 3역할만 설정 — `role:precisionTactic`은 자동 OFF 유지)**:
      - **Claude 구독·API 사용 시**: 앞 3역할은 기본값(`claude-haiku-5-5` `low`)을 그대로 둔다(Anthropic API 전용이면 `SETUP set role:exploreDir anthropic-api claude-haiku-5-5 low` 등으로 전환).
      - **ChatGPT / OpenAI만 활성 시**: 앞 3역할(`exploreDir`·`moveTactic`·`bossTactic`)을 **`gpt-6.1-luna` `low`**로 설정한다. 예: `SETUP set role:exploreDir codex-cli gpt-6.1-luna low`, `SETUP set role:moveTactic codex-cli gpt-6.1-luna low`, `SETUP set role:bossTactic codex-cli gpt-6.1-luna low` (OpenAI API 전용이면 `codex-cli` 대신 `openai-api`).
      - **Gemini API만 활성 시**: 이미 `gemini` 키를 사용하므로 4역할 모두 **`gemini-decision`** (`gemini-decision-1` `none`)으로 설정할 수 있다(정밀행동까지 켜려면 `role:precisionTactic` 포함). 예: `SETUP set role:exploreDir gemini-decision`, `SETUP set role:moveTactic gemini-decision`, `SETUP set role:bossTactic gemini-decision`.
  - 주 AI 환경별 전체 예시:
    - 예(Claude 구독만 있을 때): `SETUP set gpt claude-cli`, `SETUP set gemini claude-cli`, `SETUP set grok claude-cli` *(결정모델 3역할은 기본 `claude-cli claude-haiku-5-5 low` 유지, Celeris/Liquid 키가 있으면 위 결정모델 명령 추가)*.
    - 예(ChatGPT 구독만 있을 때): `SETUP set claude codex-cli`, `SETUP set role:front codex-cli`, `SETUP set role:roleCheck codex-cli`, `SETUP set role:exploreDir codex-cli gpt-6.1-luna low`, `SETUP set role:moveTactic codex-cli gpt-6.1-luna low`, `SETUP set role:bossTactic codex-cli gpt-6.1-luna low`.
    - 예(Anthropic API 키만 쓸 때): 6칸(`claude`~`role:roleCheck`)을 `anthropic-api`로, 결정모델 3역할은 `anthropic-api claude-haiku-5-5 low`로 설정.
    - 예(OpenAI API 키만 쓸 때): 6칸(`claude`~`role:roleCheck`)을 `openai-api`로, 결정모델 3역할은 `openai-api gpt-6.1-luna low`로 설정.
    - 예(Gemini API 키만 쓸 때): 6칸(`claude`~`role:roleCheck`)을 `gemini-api`로, 결정모델 3역할은 `gemini-decision`으로 설정.
- 확인: `SETUP status`의 `표:` 아래 줄을 확인한다(`경고:` 줄이 있으면 모델을 사용자와 다시 정한다). 로그인·키 입력 전에는 `준비 안 됨: ...`과 함께 종료 코드 `1`이 나오는 것이 정상이므로 여기서 멈추지 않고 7~10단계로 진행한다.

## 7. claude 로그인 [사용자에게 넘김] (표에 claude-cli가 있을 때)
- 전할 말: "새 일반 PowerShell 창에서 아래를 실행하고 브라우저에서 승인해 주세요.
  `& "<BRIDGE_DIR>\setup.cmd" login claude`" *(에이전트는 `<BRIDGE_DIR>`을 실제 확인된 경로로 채워서 전달)*
- 확인: `SETUP status` → `claude-cli: … 로그인 확인됨`
- 안 되면: `로그인 필요` → 7을 다시 부탁. `실행 파일 없음` 문구 → 5로.

## 8. codex 로그인 [사용자에게 넘김] (표에 codex-cli가 있을 때)
- 전할 말: "새 PowerShell 창에서 아래를 실행하고 브라우저에서 승인해 주세요.
  `& "<BRIDGE_DIR>\setup.cmd" login codex`" *(에이전트는 `<BRIDGE_DIR>`을 실제 확인된 경로로 채워서 전달)*
  (브라우저를 못 쓰면 끝에 ` --device-auth`)
- 확인: `SETUP status` → `codex-cli: … ChatGPT 로그인`

## 9. API 키 [사용자에게 넘김] (선택, 표에 API 방식이나 `liquid-decision`이 있을 때)
- 전할 말: "새 PowerShell 창에서 아래를 실행하고 키를 붙여 넣어 주세요.
  `& "<BRIDGE_DIR>\setup.cmd" key anthropic`" (OpenAI 키면 `key openai`, Gemini 키면 `key gemini`, Liquid 결정모델 키면 `key liquid`로; `<BRIDGE_DIR>`을 실제 경로로 채워 전달)
- 확인: `SETUP status` → `키 있음` (브리지가 이미 켜져 있다면 키 저장 후 브리지를 다시 시작해야 적용된다)

## 10. Celeris 키 [사용자에게 넘김] (선택, 기억 앞단 보조 판정 및 `celeris-decision` 결정모델 공용)
- 전할 말: "새 PowerShell 창에서 `& "<BRIDGE_DIR>\setup.cmd" key celeris`를 실행해 주세요." 키가 없으면 이 단계는 건너뛴다(표에 `celeris-decision`이 들어 있지 않은 한 키가 없어도 오류나 경고 없이 기억 검색을 진행한다). 키를 입력하면 기억 앞단 보조 판정 및 `celeris-decision` 결정모델 호출 시 게임 상황·호스트의 말 일부가 `inference.celeris.ai`로 전송될 수 있다.

## 11. 브리지 켜기 [사용자에게 넘김]
- 전할 말: "새 PowerShell 창에서 `& "<BRIDGE_DIR>\start-bridge.cmd"`를 실행하고 게임을 하는 동안 그 창을 켜 두세요." *(에이전트는 `<BRIDGE_DIR>`을 실제 경로로 채워 전달)*
- 확인: `curl.exe -s http://127.0.0.1:<포트>/v1/health` → `"ok":true` 및 사용할 캐릭터(`members.<이름>.ok`)가 `true`인지 확인한다. `<포트>`에는 `start-bridge.cmd` 창에 표시된 실제 포트 번호(기본 `SETUP port` 값, 보통 8331)를 넣는다.

## 12. 게임 지식 추출 (권장)

건너뛰어도 물건 이름만으로 동작한다. 지식 자료는 사용자 PC에서 만든다.

### 덤프 만들기 [사용자에게 넘김]
- 전할 말: "호스트로 게임 월드에 들어가 채팅에 `/ai kgdump`를 한 번 입력하고 추출이 끝나면 알려 주세요."
- 확인: `%USERPROFILE%\AppData\LocalLow\Pugstorm\Core Keeper\AIPlayers\knowledge-dump.json`이 생긴다.

### 지식 구축 [에이전트]
- `SETUP kg-build`를 실행한다. 게임을 찾지 못하면 `SETUP kg-build --game "<설치 폴더>"`로 지정한다.
- 확인: `게임 지식 구축 완료`와 카탈로그 경로가 출력되면 사용자에게 게임과 브리지를 다시 켜도록 안내하고 11단계 연결을 다시 확인한다.

## 13. 첫 접속·대화 확인 [사용자에게 넘김]
- 전할 말: "호스트로 게임 월드에 들어간 뒤 채팅에 `/ai claude on` (또는 `/ai on`으로 기본 Claude 입장)을 입력해 AI를 들이고, 3초 카운트다운 뒤 입장 완료(`/ai claude status`로 확인 가능)되면 `@클로드 안녕!`처럼 `@이름`(또는 `@모두`) 멘션을 붙여 말을 걸어 첫 응답을 확인해 주세요."
- 확인: 사용자가 첫 응답 확인을 알리면 14단계 안내를 전하고 설치를 마친다.

## 14. 설치 완료 후 필수 안내 및 이용 방법 전달 [에이전트]
설치가 끝나면 아래 **필수 안내사항·기본 이용 방법·질문 안내**를 사용자에게 한 번에 정리해 전달한다.

### 필수 안내사항
- **게임을 다시 켤 때**: 플레이할 때마다 먼저 `start-bridge.cmd` 창을 켜 둔 상태에서 호스트로 월드에 들어가 `/ai ... on`으로 AI를 부른다(바탕화면에 `<BRIDGE_DIR>\start-bridge.cmd` 바로가기를 만들어 두면 편하다). 브리지 창을 닫으면 AI 판단이 멈춘다.
- **업데이트 방법**: 스팀 창작마당 구독자는 스팀이 모드를 업데이트할 때 **브리지 파일도 자동으로 함께 최신화**되므로 브리지 ZIP을 다시 받을 필요가 없다(브리지 창이 켜져 있었다면 한 번 껐다 켜기만 하면 반영). 이전 토큰 기반 버전에서 업데이트한 `claude-cli` 사용자는 일반 PowerShell 창에서 `& "<BRIDGE_DIR>\setup.cmd" login claude`를 한 번 다시 실행(예전 `claude_token` 자동 정리)하고 브리지를 재시작해야 한다.
- **데이터·비용**: 제작자 중계 서버는 없으며, 내 PC(`127.0.0.1`)에서 사용자가 선택한 AI 서비스(Anthropic / OpenAI / Google, 및 선택적 결정모델·보조 판정 키 설정 시 Celeris `inference.celeris.ai` / Liquid `api.liquid.ai`)로 직접 전송된다. 구독 한도·API 비용은 본인 계정에 부과된다. Claude 구독 CLI(`claude-cli`) 로그인 시에는 Anthropic 공식 Claude Code CLI의 기본 동작에 따라 로그인한 Claude 계정 이메일이 Anthropic 요청 문맥에 포함될 수 있다.
- **채팅 기록 범위**: `@이름` 또는 `@모두` 멘션이 붙은 채팅만 AI를 즉시 호출한다. 멘션 없는 일반 채팅은 바로 호출하지 않지만, AI가 월드에 있는 동안 들은 내용은 로컬 기억 DB(`memory.sqlite`)에 저장되어 이후 기억 검색 시 선택한 AI 서비스로 전달될 수 있다.

### 기본 이용 방법
- **동료 입장·퇴장 (최대 4명 동시 가능)**:
  - 입장: `/ai claude on` *(또는 `/ai on`)*, `/ai gpt on`, `/ai gemini on`, `/ai grok on`
  - 상태 확인: `/ai <이름> status`
  - 퇴장: `/ai off` *(전원)*, `/ai <이름> off` *(특정 캐릭터)*
- **말 걸기 (`@멘션`, 조사 가능 예: `@클로드야`)**:
  - `@클로드`, `@지피티` *(또는 `@챗지피티`)*, `@제미나이` *(또는 `@제미니`)*, `@그록`, `@모두`
- **부탁·활용 예시**:
  - 채집·제작: `@클로드 구리 좀 캐서 용광로에 구워 줘`, `@지피티 주석 곡괭이 만들어 줘`
  - 역할 맡기기(재접속 후에도 유지): `@클로드 앞으로 기지 농사랑 요리 맡아 줘`
  - 탐험·기지: `@모두 같이 탐험 가자`, `@클로드 여기를 전초기지로 해 줘`
- **반응이 없을 때**: `start-bridge.cmd` 창이 켜져 있는지와 오류 출력을 먼저 확인한다.

### 모드 관련 질문 안내 (사용자에게 꼭 전할 말)
- "앞으로 모드 사용법, 명령어, 캐릭터별 AI·모델·포트 변경, 업데이트 방법, 오류 해결 등 **이 모드와 관련해 궁금한 점이 있으면 언제든 저(Claude Code / Codex)에게 그대로 물어보시면 됩니다.** 설치된 브리지·문서(`README.md`, `INSTALL.md`, `ARCHITECTURE.md`)와 로그를 확인해 바로 답변해 드릴 수 있습니다."
