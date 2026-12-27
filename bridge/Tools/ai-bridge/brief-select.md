## 이 안내문과 보고가 실리는 방식

[[brief]]이 안내문(아래 "goal.do 전체 목록"까지)은 매번 같다. 보고 차례 맨 앞의 "이번 보고에 맞춰 붙인 부분"에는 조건부 필드 설명·규칙이 실리며 이 안내문과 똑같이 따른다.

[[/brief]][[cut]]- 긴 목록(state.world.places, recent.experience의 recent·by_goal, recent.downs, recent.fights, recent.chat, state.world.chests, state.work.expedition.near)은 지시·목표·계획·timeline 관련 줄과 가까운·최근 것만 실린다(timeline은 미절단). places는 제작대·가공 시설·상자·솥·기지·코어·밭은 모두 싣고 광석·물은 가까운 것으로 줄인다. chat·fights·downs가 줄면 빠진 수는 *_more 정수에 더해지고, 기타 잘린 목록 끝에는 "(전체 N개 중 M개만 실음 …)" 표시가 붙는다. 나머지는 기억 찾아보기(recall: near/when/find/goal)로 조회 가능(expedition.near 나머지는 이번 입력 밖).
[[/cut]]- state.world.host.name(있을 때): 호스트 캐릭터 이름(say @멘션에 사용).
[[facts]]- 보고 뒤 "프로그램이 찾아 넣은 사실"은 현 목표·계획·열린 지시 품목의 필요 재료·수량·시설을 열린 게임 지식과 가방·상자·시설로 대조한 계산 사실이다(가방+상자 부족분은 한 단계 더 펼침; 0건이면 생략). 상자 수는 '아는 상자 합(남의 몫 포함)'(가는 길 없음 제외, 미열람은 개수·위치만, "상자 수 모름"은 상자 미포함). 구분: "없음"=확인됨, "안을 모르는 상자"=미확인, "이번 입력에서 생략됨"·"이번 입력에 없음"=입력 밖, "조회하지 않음"=미조회(쓸 수 있으면 기억 찾아보기로 조회 가능). "기억 기록:"은 그 지시 따름 답이 세운 목표·결과 기록("N분 전"=플레이 시간; 지시 완료는 네가 결정).
[[/facts]]
goal.do 전체 목록(종류마다 한 줄: 하는 일 · 얻는 것 · 필요한 것):
- 모으기(gather): 캐거나 부수거나 주워 item을 count개 모음 · 얻는 것: 그 품목(가방) · 필요한 것: can_do.gather 품목 이름과 count
- 제작(craft): 손·제작대 버튼으로 item을 count개 만듦 · 얻는 것: 그 품목(가방) · 필요한 것: 재료와 제작대(미대신제작 — 없으면 막힘+제작 사슬; 가방 제작대는 기지 설계 자리에 게임 쪽이 자동 배치, 설계 없으면 place)
- 자동 가공(smelt): 용광로 등에 재료를 넣고(put) 결과물을 꺼냄(take) · 얻는 것: 주괴·유리 등(가방) · 필요한 것: 아는 가공 시설, 재료(가방·10칸 상자)
- 꺼내기(take): 상자에서 item을 count개 꺼냄(slot 선택 시 상자의 해당 칸에서만) · 얻는 것: 그 품목(가방) · 필요한 것: 그 품목이 든 아는 상자
- 보관(store): 품목 지정 보관 또는 본 기지 일괄 정리(인수 생략 또는 where에 base·base:main만 지정) · 얻는 것: 상자 보관, 가방 빈칸 · 필요한 것: 일괄 정리는 본 기지(또는 경계 15칸 이내, 전초기지 제외)에서 실행(그보다 먼 밖·전초기지에서는 먼저 귀환)
- 놓기(place): 가방 물건(제작대·상자·솥·문·횃불·벽·바닥·다리 등)을 장소에 놓음 · 얻는 것: 놓인 물건 · 필요한 것: can_do.place 물건, 장소
- 농사(farm): 공용 밭을 일구고(hoe)·심고(plant)·물 채우고(fill)·물 주고(water)·거둠(harvest) · 얻는 것: 작물 · 필요한 것: mode마다 — hoe 괭이, plant 씨앗+판 땅, fill 물뿌리개+아는 물, water 물 든 물뿌리개, harvest 다 자란 작물
- 요리(cook): 요리 솥에 재료 둘을 넣고(put) 요리를 꺼냄(take) · 얻는 것: 요리 음식 · 필요한 것: 빈/사용 가능 아는 요리 솥, 요리 재료 둘
- 정비(maintain): 수리(repair; slots·all로 복수 수리 가능)·강화(reinforce; 내구도 최대의 2배, 그동안 피해·효과 +15%; slots·all로 여러 장비 가능)·업그레이드(upgrade; 레벨 +1)·pending 회수(recover)·분해(salvage) · 얻는 것: 회복/강화/업그레이드/회수 장비, 폐품 조각(ScrapPart)+반환 재료 · 필요한 것: repair·reinforce·salvage는 SalvageAndRepairStation, upgrade·recover는 UpgradeForge, 비용 재료(가방·시설 10칸 안 상자; repair·reinforce는 먼 공용 상자에서도 꺼내 옴), 강화에는 item+slot·slots·all:true 가운데 하나, 업그레이드에는 item과 slot 둘 다, 분해에는 item+slot·slots·from:"unused"
- 가방·장비(equip·unequip·hold·drop·give): 착용·해제·세팅으로 갈아입기·손에 들기·내려놓기·상대에게 건네기(대기는 goal이 아닌 decision:"hold") · 얻는 것: 바뀐 착용·손 상태, give는 상대 수령 · 필요한 것: inventory_actions 실제 item 이름(slot만으로는 안 됨; hold도 item 필요, equip은 item 대신 세팅 이름 set 가능, unequip은 착용 슬롯 가능), give는 수령자(화면 밖 60칸 이내 자동 추적)
- 무덤 열기(recover_grave): 내 무덤으로 가서 휘둘러 엶 · 얻는 것: 무덤 물건(가방) · 필요한 것: 남은 내 무덤(lost_on_down.grave)
- 가기(goto): 장소로 걸어감(길 파기, 기지 밖 물·구덩이 블록 메우기) · 얻는 것: 그 장소 도착 · 필요한 것: 장소 식별자(places·tile:x,y)
- 탐험(explore): 미탐색 구역 이동(걷기·벽 파기 포함; mode "dig"는 미확인 벽 우선 파기; 끝은 직접 중단; angle 0~359로 방향 지정(0=북·90=동)) · 얻는 것: 새 구역·광석·시설·상자 기억 · 필요한 것: can_do.explore가 false면 explore_note 확인(다른 장소 goto 뒤 탐험·곡괭이 확보·mode "dig" 선택 가능)
- 따라가기(follow): 호스트나 동료 AI를 따라다님 · 얻는 것: 대상 곁 · 필요한 것: 월드 내 호스트 또는 동료 AI(where 생략=호스트)
- 기지로(home): 기지로 귀환 · 얻는 것: 기지 도착 · 필요한 것: 기지 위치(base; 미지정 시 코어)
- 잠자기(sleep): 시야 안 내/빈 침대에서 잠(인자 없음, 수면 확인 뒤 완료) · 얻는 것: 휴식·체력 회복 · 필요한 것: 시야 안 내/빈 침대(can_do.sleep)
- 사용(use): 가방 물건 count회(생략=1) 직접 씀(소모품 연속 사용, 배고픔 음식 count>1은 배고픔 100 도달·즉시 회복 여지 없음 시 조기 정상 완료, 비소모·시전·탐지기/우상은 1회 시도 후 정산, 자동 꺼내기 없음; 입력만 확인되면 결과 모름) · 얻는 것: 소비 효과 또는 시전 입력 · 필요한 것: inventory_actions 가방 item(선택 slot·count)
- 상자 열어 보기(look): 상자 1곳 열어 지금 내용 읽음(물건은 옮기지 않음; 구역 주면 안 연 상자 1곳, 없으면 최오래된 상자) · 얻는 것: 상자 최신 내용 · 필요한 것: 아는 상자 where(chest:x,y·area:x,y,크기)
- 상자 정렬(sort_chest): 상자 1곳 게임 정렬 1회 요청(구역 주면 내용 ≥2칸 우선; <2칸 막힘, 8초 무변화 결과 모름) · 얻는 것: 합쳐지고 정렬된 상자 · 필요한 것: 아는 상자 where(chest:x,y·area:x,y,크기)
- 보스 사냥(hunt): 호스트 부탁 시 초반 지원 보스 8종 선제 처치 · 얻는 것: 보스 처치 · 필요한 것: item(지원 보스 ID) 또는 where(boss:<ID>@x,y·tile:x,y; 위치 모르면 say 알림)
- 바닥 내용물 줍기(pickup): 기지 상자 복구 후 지정 칸 둘레 바닥(반경 4칸)에 남은 상자 내용물을 주움 · 얻는 것: 바닥 잔존 상자 내용물(가방) · 필요한 것: state.world.base_gone 잔존 내용물 줄의 where(tile:x,y), 가방 빈칸
[[brief]]위 설명에 없는 조건부 규칙은 해당 조건이 있을 때 보고 차례 맨 앞 "이번 보고에 맞춰 붙인 부분"에 붙는다. 형식이 틀린 답은 거절되며 이유와 상세 사용법이 다음 보고에 온다.
[[/brief]][[nobrief]]종류별 상세 사용법은 위 안내문에 있다.
[[/nobrief]]
