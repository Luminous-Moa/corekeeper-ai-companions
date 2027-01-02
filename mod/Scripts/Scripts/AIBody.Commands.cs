// AIBody.Commands — extracted from the existing implementation; behavior and state ownership are unchanged.
using System;
using System.Collections.Generic;
using System.Text;
using Pug.UnityExtensions;
using PugTilemap;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Physics;
using Unity.Transforms;
using UnityEngine;

public static partial class AIBody
{

    // ------------------------------------------------------------- chat commands (host only, AI present)

    public static void HandleCommand(World server, Entity player, string arg, string[] parts)
    {
        float now = Time.realtimeSinceStartup;
        switch (arg)
        {
            case "look":
            case "보기":
                StartSkill(server, player, new LookSkill(), now);
                break;
            case "inv":
            case "가방":
                StartSkill(server, player, new InvSkill(), now);
                break;
            case "goto":
            case "가기":
            {
                if (parts.Length >= 3 && parts[2].Equals("me", StringComparison.OrdinalIgnoreCase) || parts.Length >= 3 && parts[2] == "나")
                {
                    float3 host = HostPosition(server, player);
                    StartSkill(server, player, TunnelSkill.FastWalk(host.xz.RoundToInt2(), "호스트"), now);
                }
                else if (parts.Length >= 4 && int.TryParse(parts[2], out int x) && int.TryParse(parts[3], out int z))
                {
                    StartSkill(server, player, TunnelSkill.FastWalk(new int2(x, z), "좌표"), now);
                }
                else
                {
                    AIPlayerSpikeMod.Reply("사용법: /ai goto me · /ai goto x z");
                }
                break;
            }
            case "mine":
            case "캐기":
            {
                if (parts.Length >= 4 && int.TryParse(parts[2], out int x) && int.TryParse(parts[3], out int z))
                {
                    StartSkill(server, player, new MineSkill(new int2(x, z), false) { UserCommand = true }, now);
                }
                else
                {
                    bool oreOnly = parts.Length >= 3 && (parts[2].Equals("ore", StringComparison.OrdinalIgnoreCase) || parts[2] == "광석");
                    StartSkill(server, player, new MineSkill(null, oreOnly) { UserCommand = true }, now);
                }
                break;
            }
            case "detonate":
            {
                // TEST ONLY (폭발 벽 터뜨리기 1차): judge, walk to the stand, warn, one swing, back off (AIDetonate.cs)
                // 2차 X12: 'failswing' fails the skill right after the swing (the dodge takes over)
                if (parts.Length >= 4 && int.TryParse(parts[2], out int x) && int.TryParse(parts[3], out int z))
                    StartSkill(server, player, new DetonateSkill(new int2(x, z)) { FailAfterSwing = parts.Length >= 5 && parts[4].ToLowerInvariant() == "failswing" }, now);
                else AIPlayerSpikeMod.Reply("[시험용] 사용법: /ai <멤버> detonate x z [failswing]");
                break;
            }
            case "detprobe":
            {
                // TEST ONLY (폭발 벽 D0 탐침): one swing / one input frame at x z, DETPROBE lines for 10 s
                string mode = parts.Length >= 5 ? parts[4].ToLowerInvariant() : "swing1";
                if (parts.Length >= 4 && int.TryParse(parts[2], out int x) && int.TryParse(parts[3], out int z) && (mode == "swing1" || mode == "tap" || mode == "side"))
                    StartSkill(server, player, new DetProbeSkill(new int2(x, z), mode), now);
                else AIPlayerSpikeMod.Reply("[시험용] 사용법: /ai <멤버> detprobe x z [swing1|tap|side]");
                break;
            }
            case "qsprobe":
            {
                AIQuickStackProbe.Command(server, player, parts, now);
                break;
            }
            case "stop":
            case "멈춤":
            {
                bool hadGoal = AIBrain.Goal.kind != GoalKind.None;
                AIBaseTidyRun.HostStop();   // review-D 꼭3: this member's base move — not struck: let go; struck or carried: put back on its own tile
                AIBaseWidenRun.HostStop();   // 기지 넓히기 W2 (2.8): this member lets go of the widen dig job (it stays open for another member)
                AIFarmGroundFixRun.HostStop();   // the ground fix: this member lets go of its pit row (it stays open for any member)
                int[] stopOrders = AIPlanner.CarriedIds(AIBrain.Goal.source);
                long stopCauseSeq = AITimelineSeq.Next();
                AIWarpRuntime.MarkHostStopDuringTeleport();
                AIPlanner.Disable("/ai stop", server, player, stopCauseSeq);
                AIBrain.ClearGoal(new GoalEnd("/ai stop", "cancelled") { By = EndBy.Host, Orders = stopOrders, CauseSeq = stopCauseSeq });
                AIBrain.SalvTakeHostStop();   // 분해대 되찾기 자동 검수 중-2: the code's take let go (no failure), none started until a new goal (after the clear: its goal revision)
                AIBaseTidyRun.TakeHostStop();   // stops this member's chest-take skill and blocks new takes until the goal revision changes
                AIBrain.CombatScriptHostStop(now);
                if (Current != null && Current.Status == SkillStatus.Running) Stop(server, player, now, "/ai stop", hard: true);
                else AIPlayerSpikeMod.Reply("AI: 하던 기술이 없습니다. 제자리에 서 있습니다.");
                AIBrain.DropOwedCall("/ai stop");   // 3차 실기 #417
                if (hadGoal) AIPlayerSpikeMod.Reply("AI 목표 해제(/ai stop).");
                break;
            }
            case "goal":
            case "목표":
                AIBrain.HandleGoalCommand(server, player, parts);
                break;
            case "walktest":
                StartSkill(server, player, new WalkTestSkill(), now);
                break;
            case "dig":
            case "파기":
            {
                if (parts.Length >= 4 && int.TryParse(parts[2], out int x) && int.TryParse(parts[3], out int z))
                {
                    var t = new int2(x, z);
                    bool isWall = new AITileReader(server).HasWall(t, out _, out _, out _);
                    StartSkill(server, player, new TunnelSkill(t, isWall, false, "좌표") { UserCommand = true }, now);   // User command skips placed-wall dig-fill closing.
                }
                else AIPlayerSpikeMod.Reply("사용법: /ai dig x z (그 칸까지 벽을 뚫으며 감)");
                break;
            }
            case "craftinfo":
                AICraft.Diagnose(server, player);
                break;
            case "breaktest":
            {
                // TEST ONLY: break the nearest visible object of a kind (/ai breaktest Mushroom)
                if (parts.Length < 3 || !Enum.TryParse(parts[2], out ObjectID bid)) { AIPlayerSpikeMod.Reply("사용법: /ai breaktest <ObjectID>"); break; }
                Entity best = Entity.Null; float bd = float.MaxValue; float3 me = Pos(server, player);
                var emb = server.EntityManager;
                using (var q = emb.CreateEntityQuery(ComponentType.ReadOnly<ObjectDataCD>(), ComponentType.ReadOnly<LocalTransform>(), ComponentType.ReadOnly<HealthCD>()))
                using (var ents = q.ToEntityArray(Allocator.Temp))
                    foreach (var e in ents)
                    {
                        if (emb.GetComponentData<ObjectDataCD>(e).objectID != bid || BreakSkill.NoDamage.Contains(e)) continue;
                        float3 p = emb.GetComponentData<LocalTransform>(e).Position;
                        float d = math.distance(me.xz, p.xz);
                        if (AIVision.CanSee(me, p.xz) && d < bd) { bd = d; best = e; }
                    }
                if (best == Entity.Null) { AIPlayerSpikeMod.Reply($"보이는 {bid} 없음"); break; }
                StartSkill(server, player, new BreakSkill(best) { UserCommand = true }, now);
                break;
            }
            case "craft":
            {
                // TEST ONLY: craft directly (hand, or the nearest station in view that offers it)
                if (parts.Length < 3 || !Enum.TryParse(parts[2], out ObjectID cid)) { AIPlayerSpikeMod.Reply("사용법: /ai craft <ObjectID> [N]"); break; }
                int cn = parts.Length >= 4 && int.TryParse(parts[3], out int cnn) ? cnn : 1;
                if (AITestSwitches.ChestSortActive && !TestChestOk(server, player, cid, true, null)) break;   // 상자분류정리 K3 3-2 (HEAD 결정)
                if (AICraft.HandRecipes(server, player).Contains(cid)) { StartSkill(server, player, new CraftSkill(cid, cn, Entity.Null, "손"), now); break; }
                var cst = AICraft.StationsInView(server, player).Find(s => s.recipes.Contains(cid));
                if (cst == null) { AIPlayerSpikeMod.Reply($"{cid}: 손 제작도 아니고 보이는 제작대도 없음"); break; }
                StartSkill(server, player, new CraftSkill(cid, cn, cst.entity, $"{cst.id}"), now);
                break;
            }
            case "place":
            {
                // /ai place <ObjectID> [x z [force]] — with a tile: that tile (코어-안전지대 단계 1; force = try the
                // core's protected zone too, to measure it)
                if (parts.Length < 3 || !Enum.TryParse(parts[2], out ObjectID pid)) { AIPlayerSpikeMod.Reply("사용법: /ai place <ObjectID> [x z [force]]"); break; }
                if (AITestSwitches.ChestSortActive && !TestChestOk(server, player, pid, false, parts.Length >= 5 && int.TryParse(parts[3], out int tqx) && int.TryParse(parts[4], out int tqz) ? new int2(tqx, tqz) : (int2?)null)) break;   // 상자분류정리 K3 3-2
                if (parts.Length >= 5 && int.TryParse(parts[3], out int px) && int.TryParse(parts[4], out int pz))
                    StartSkill(server, player, new PlaceSkill(pid, new int2(px, pz), parts.Length >= 6 && parts[5].Equals("force", StringComparison.OrdinalIgnoreCase)), now);
                else StartSkill(server, player, new PlaceSkill(pid), now);
                break;
            }
            case "baseprobe":
                AIBaseProbe.Command(server, player, parts);
                break;
            case "basearea":
                // TEST ONLY 기지범위LLM S2: /ai basearea dump [r] — the area-input v1 round the main base to a file (AIBaseAreaRead)
                AIBaseAreaRead.Command(server, player, parts);
                break;
            case "baseplan":
                // TEST ONLY 기지 설계 B8a: /ai baseplan judge [member] · show · clear · reload (AIBasePlan)
                AIBasePlan.Command(server, player, parts);
                break;
            case "edge":
                AIEdge.Command(server, player, parts);
                break;
            case "bridge":
                AIPlanner.HealthProbe();
                break;
            case "heals":
            {
                // TEST ONLY: which items heal (game data) — the AI's healing items and some common foods.
                var list = new List<string>();
                foreach (var h in AIItems.HealingInInventory(server, player)) list.Add($"{h.id} x{h.count}: {h.info}");
                var probe = new List<string>();
                foreach (var id in new[] { ObjectID.HeartBerry, ObjectID.FoodRation, ObjectID.Mushroom, ObjectID.GlowingTulipFlower, ObjectID.BombPepper, ObjectID.HealingPotion })
                    probe.Add($"{id}: {(string.IsNullOrEmpty(AIItems.HealInfo(server, id, 0)) ? "회복 없음" : AIItems.HealInfo(server, id, 0))}");
                AIPlayerSpikeMod.Log($"TEST-ONLY heals: inventory=[{string.Join("; ", list)}] probe=[{string.Join("; ", probe)}]");
                AIPlayerSpikeMod.Reply($"[시험용] 가방의 회복 아이템: {(list.Count == 0 ? "없음" : string.Join(", ", list))}");
                break;
            }
            case "give":
            case "equip":
            case "fill":
                // TEST ONLY (ai2 tests; 치트모드-전투보완 5): items into the bag or a gear slot, the bag filled (AITestGear).
                // give without slot=/lvl=/dur= is as before: the first empty slot of the main inventory (N8, 재실기 2026-11-09)
                AITestGear.Command(server, player, arg, parts);
                break;
            case "gearset":
                AIGearSets.Command(server, player, parts);
                break;
            case "hand":
            {
                // TEST ONLY (치트모드-전투보완 5): the hotbar slot the hand holds, for the state a scene starts in. Not kept:
                // the next skill chooses its own slot again.
                // 실기 1판 D5: "hand <slot> weapon" also makes that slot's weapon the AI's chosen weapon (the record the
                // attack follows before the hand — the AI fought with the WoodSword it had chosen earlier while the
                // script had put an IronSword in its hand). Only that record is written (AIInventory.TestOnlyChooseWeapon).
                var hw = new List<string>(); for (int i = 2; i < parts.Length; i++) hw.Add(parts[i]);
                if (AITestRules.ParseHand(hw, out int hs, out bool asWeapon))
                {
                    var emh = server.EntityManager;
                    var hb = emh.GetBuffer<ContainedObjectsBuffer>(player, true);
                    string held = hs < hb.Length && hb[hs].objectID != ObjectID.None ? hb[hs].objectID.ToString() : "빈칸";
                    string wasWeapon = null;
                    if (asWeapon)
                    {
                        bool chosen = AIInventory.TestOnlyChooseWeapon(server, player, hs, out wasWeapon, out bool hEmpty, out bool hWeapon, out bool hBroken);
                        string bad = AITestRules.HandWeaponProblem(hEmpty, hWeapon, hBroken) ?? (chosen ? null : "고른 무기 기록을 쓰지 못함");
                        if (bad != null) { AIPlayerSpikeMod.Reply($"[시험용] {AIAgent.Cur.Name} 손 칸 {hs}({held})을(를) 고른 무기로 삼지 않음: {bad}. 손 칸도 바꾸지 않음"); break; }
                    }
                    int was = _slot; _slot = hs;
                    AIPlayerSpikeMod.Log($"TEST-ONLY hand slot={hs} was={was} item={held}{(asWeapon ? $" weapon=chosen was_weapon={wasWeapon}" : "")}");
                    AIPlayerSpikeMod.Reply(asWeapon
                        ? $"[시험용] {AIAgent.Cur.Name} 손 칸 {was} → {hs}({held}), 고른 무기도 {held}(전 {(wasWeapon == "none" ? "없음" : wasWeapon)}). 그 칸의 물품이 바뀌거나 부서지면 AI가 스스로 잊음"
                        : $"[시험용] {AIAgent.Cur.Name} 손 칸 {was} → {hs}({held}). 계속 고정하지 않음(다음 기술이 다시 고름)");
                }
                else AIPlayerSpikeMod.Reply("사용법: /ai hand <0~9> [weapon] (weapon: 그 칸의 무기를 AI의 '고른 무기'로도 삼음)");
                break;
            }
            case "take":
            {
                // TEST ONLY (ai2 tests): remove every stack of an item from the AI's inventory on the server (e.g. take
                // the copper pick away to set up a "tool short" case).
                if (parts.Length >= 3 && Enum.TryParse(parts[2], true, out ObjectID tid) && tid != ObjectID.None)
                {
                    var em = server.EntityManager;
                    var buf = em.GetBuffer<ContainedObjectsBuffer>(player);
                    int n = 0;
                    for (int i = 0; i < buf.Length; i++)
                    {
                        if (buf[i].objectID != tid) continue;
                        var s = buf[i]; s.objectData = new ObjectDataCD(); s.auxDataIndex = 0; buf[i] = s; n++;
                    }
                    AIPlayerSpikeMod.Log($"TEST-ONLY take: removed {n} stack(s) of {tid} from the AI inventory");
                    AIPlayerSpikeMod.Reply($"[시험용] {AIAgent.Cur.Name} 가방에서 {tid} {n}칸 뺌");
                }
                else AIPlayerSpikeMod.Reply("사용법: /ai take <ObjectID>");
                break;
            }
            case "findwall":
            {
                // TEST ONLY (setup aid): nearest tiles the AI has seen (memory) with a wall of this kind.
                if (parts.Length < 3 || !Enum.TryParse(parts[2], true, out ObjectID wid)) { AIPlayerSpikeMod.Reply("사용법: /ai findwall <ObjectID>"); break; }
                var tr = new AITileReader(server);
                int2 c = TileOf(Pos(server, player));
                var found = new List<(float d, int2 t)>();
                var tsOk = new Dictionary<int, bool>();
                for (int x = -110; x <= 110; x++) for (int z = -110; z <= 110; z++)
                {
                    int2 t = c + new int2(x, z);
                    if (!AITravel.Known(t) || !tr.HasWall(t, out TileCD w, out _, out _)) continue;
                    if (!tsOk.TryGetValue(w.tileset, out bool ok)) { ok = AIWallData.TryGet(server, w.tileset, out _, out _, out ObjectID o) && o == wid; tsOk[w.tileset] = ok; }
                    if (ok) found.Add((math.length(new float2(x, z)), t));
                }
                found.Sort((a, b) => a.d.CompareTo(b.d));
                var fs = new List<string>();
                for (int i = 0; i < found.Count && fs.Count < 8; i++) fs.Add($"({found[i].t.x},{found[i].t.y}) {found[i].d:F0}");
                AIPlayerSpikeMod.Log($"TEST-ONLY findwall {wid}: {found.Count} seen tiles; nearest {string.Join(" | ", fs)}");
                AIPlayerSpikeMod.Reply($"[시험용] {wid} 본 칸 {found.Count}: {(fs.Count > 0 ? fs[0] : "-")}");
                break;
            }
            case "rmstation":
            {
                // TEST ONLY (ai2, to see "station seen gone"): destroy the crafting station entity at tile x z on the
                // server, as if someone had picked it up. Claude's memory notices only when it sees the spot.
                if (parts.Length < 4 || !int.TryParse(parts[2], out int rx) || !int.TryParse(parts[3], out int rz)) { AIPlayerSpikeMod.Reply("사용법: /ai rmstation x z"); break; }
                var em = server.EntityManager;
                Entity hit = Entity.Null; ObjectID hid = ObjectID.None;
                using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<CanCraftObjectsBuffer>(), ComponentType.ReadOnly<ObjectDataCD>(), ComponentType.ReadOnly<LocalTransform>()))
                using (var ents = q.ToEntityArray(Allocator.Temp))
                    foreach (var e in ents)
                        if (!em.HasComponent<PlayerGhost>(e) && math.all(TileOf(em.GetComponentData<LocalTransform>(e).Position) == new int2(rx, rz))) { hit = e; hid = em.GetComponentData<ObjectDataCD>(e).objectID; }
                // also a chest (생활-기지 T10: "own chest gone" without the host breaking a chest that holds items)
                if (hit == Entity.Null)
                    using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<InventoryAutoTransferEnabledCD>(), ComponentType.ReadOnly<ObjectDataCD>(), ComponentType.ReadOnly<LocalTransform>()))
                    using (var ents = q.ToEntityArray(Allocator.Temp))
                        foreach (var e in ents)
                            if (!em.HasComponent<PlayerGhost>(e) && math.all(TileOf(em.GetComponentData<LocalTransform>(e).Position) == new int2(rx, rz))) { hit = e; hid = em.GetComponentData<ObjectDataCD>(e).objectID; }
                if (hit == Entity.Null) { AIPlayerSpikeMod.Reply("[시험용] 그 칸에 제작대·상자 없음"); break; }
                em.DestroyEntity(hit);
                AIPlayerSpikeMod.Log($"TEST-ONLY rmstation: destroyed {hid} at ({rx},{rz}) on the server");
                AIPlayerSpikeMod.Reply($"[시험용] {hid} ({rx},{rz}) 없앰");
                break;
            }
            case "hp":
            {
                // TEST ONLY (ai2 tests): set the AI's current health (for the low-health fight test). 치트모드-전투보완 5:
                // the upper limit is the max with conditions (gear, the well-fed bonus), as /ai arena go — h.maxHealth
                // held 107 at 100; "hp full" sets that max.
                if (parts.Length >= 3)
                {
                    var em = server.EntityManager;
                    var h = em.GetComponentData<HealthCD>(player);
                    int max = em.HasBuffer<SummarizedConditionEffectsBuffer>(player) ? h.GetMaxHealthWithConditions(em.GetBuffer<SummarizedConditionEffectsBuffer>(player, true)) : h.maxHealth;
                    int hpv; string oneHitNote = "";
                    if (AITestRules.IsOneHit(parts[2]))
                    {
                        // 2d-1a 재실기 3: "hp onehit <kind>" — the health the combat script reads as one-hit-down against that kind
                        // with my armour now (a potion's or a level's armour no longer breaks a fixed "hp 35")
                        if (parts.Length < 4 || !Enum.TryParse(parts[3], true, out ObjectID okind) || okind == ObjectID.None) { AIPlayerSpikeMod.Reply("사용법: /ai <멤버> hp onehit <적 ObjectID>"); break; }
                        if (!TestOneHit(server, player, okind, max, now, out CombatHitTaken ot, out string owhy) || (hpv = AITestRules.OneHitHp(ot, max)) <= 0)
                        {
                            AIPlayerSpikeMod.Log($"TEST-ONLY hp onehit {okind} refused: {owhy}");
                            AIPlayerSpikeMod.Reply($"[시험용] {okind}의 한 대를 셈하지 못함: {owhy}");
                            break;
                        }
                        // 원거리 R2 (TEST ONLY, cs-bow-careful): "hp onehit <kind> <n>" — n such hits (2..5): hitsICanTake = n
                        if (parts.Length >= 5 && int.TryParse(parts[4], out int ntimes) && ntimes >= 2 && ntimes <= 5) hpv = AITestRules.OneHitHpTimes(hpv, ntimes, max);
                        oneHitNote = $" (onehit {okind}: oneHit={ot.OneHit}({ot.Src}; base {ot.Base} {ot.BaseSrc}, armor {ot.ArmorValue}, taken {ot.Min}~{ot.Max}) max={max} hitsICanTake={AICombatFacts.HitsICanTake(hpv, ot.OneHit)})";
                    }
                    else if (!AITestRules.HpTarget(parts[2], max, out hpv)) { AIPlayerSpikeMod.Reply("사용법: /ai hp <N> · /ai hp full · /ai hp onehit <적 ObjectID> · /ai hp down"); break; }
                    int before = h.health;
                    // hp down (무덤 장면 v2): health 0 on the server entity; the game's death (CheckForDeadPlayerSystem,
                    // SpawnGraveForDeadPlayerSystem) and the mod's down (AICombat vitals > 0 -> <= 0, AIGrave.OnDown)
                    // follow from it as for a real down. Refused under nodeath / invincible.
                    bool down = AITestRules.IsHpDown(parts[2]);
                    string no = down ? AITestRules.HpDownRefusal(AIAgent.Cur.NoDeath, AIAgent.Cur.Invincible, before) : null;
                    if (no != null)
                    {
                        string fix = AIAgent.Cur.NoDeath ? $". 끄기: /ai {AIAgent.Cur.Id} nodeath off" : AIAgent.Cur.Invincible ? $". 끄기: /ai {AIAgent.Cur.Id} invincible off" : "";
                        AIPlayerSpikeMod.Log($"TEST-ONLY hp down refused: {no} (member={AIAgent.Cur.Id} health {before})");
                        AIPlayerSpikeMod.Reply($"[시험용] {AIAgent.Cur.Name} 안 쓰러뜨림: {no}{fix}");
                        break;
                    }
                    h.health = hpv;
                    em.SetComponentData(player, h);
                    AICombatSense.NoteTestHp(hpv);
                    if (!down) AIBrain.TestHpBaseline(hpv);
                    if (!down) AIVitals.TestHpBaseline(hpv);   // 재실기 5 후속: nor a hurt in the vitals' history (self-defence '체력이 줄어듦')
                    AIPlayerSpikeMod.Log($"TEST-ONLY hp: AI health {before} -> {h.health}{(down ? " (forced down)" : "")}{oneHitNote}");
                    AIPlayerSpikeMod.Reply($"[시험용] {AIAgent.Cur.Name} 체력 {before} → {h.health}");
                }
                break;
            }
            case "hunger":
            {
                // TEST ONLY (생활-기지 tests): /ai hunger N sets the AI's hunger (hunger only drops with distance walked);
                // /ai hunger alone logs the hunger value of the bag's food and some common foods (game data).
                var em = server.EntityManager;
                if (parts.Length >= 3 && int.TryParse(parts[2], out int hv) && em.HasComponent<HungerCD>(player))
                {
                    var hc = em.GetComponentData<HungerCD>(player);
                    int before = hc.hunger;
                    hc.hunger = math.clamp(hv, 0, 100);
                    em.SetComponentData(player, hc);
                    AIPlayerSpikeMod.Log($"TEST-ONLY hunger: AI hunger {before} -> {hc.hunger}");
                    AIPlayerSpikeMod.Reply($"[시험용] {AIAgent.Cur.Name} 배고픔 {before} → {hc.hunger}");
                    break;
                }
                var probe = new List<string>();
                foreach (var f in AIFood.InBag(server, player)) probe.Add($"bag {f.id} x{f.count} +{f.hunger}");
                foreach (var id in new[] { ObjectID.FoodRation, ObjectID.Mushroom, ObjectID.HeartBerry, ObjectID.BombPepper, ObjectID.GlowingTulipFlower, ObjectID.LarvaMeat })
                    probe.Add($"{id} +{AIFood.HungerAdd(server, id, 0)}");
                AIPlayerSpikeMod.Log($"TEST-ONLY hunger values: [{string.Join("; ", probe)}]");
                AIPlayerSpikeMod.Reply($"[시험용] 배고픔 값: {string.Join(", ", probe)}");
                break;
            }
            case "tiles":
                TestOnlyTiles(server, player);
                break;
            case "nonew":
                AITravel.SetTestNothingNew(!AITravel.TestOnlyNothingNew);
                AIPlayerSpikeMod.Log($"TEST-ONLY nonew: pretend nothing unseen = {AITravel.TestOnlyNothingNew}");
                AIPlayerSpikeMod.Reply($"[시험용] 못 본 구역 없음 가정: {(AITravel.TestOnlyNothingNew ? "켬" : "끔")}");
                break;
            case "hostto":
            {
                // TEST ONLY (user allowed moving the host): the game's own map-waypoint teleport for the HOST's local
                // player (PlayerController.QueueInputAction(UIInputAction.Teleport), as MapMarkerUIElement does).
                // "/ai hostto ai" = next to Claude; "/ai hostto x z" = that tile.
                float2 to;
                if (parts.Length >= 3 && (parts[2] == "ai" || parts[2] == "claude"))
                {
                    var tr = new AITileReader(server);
                    int2 c = TileOf(Pos(server, player));
                    int2 best = c;
                    foreach (var d in new[] { new int2(0, 2), new int2(0, -2), new int2(2, 0), new int2(-2, 0), new int2(0, 1), new int2(1, 0), new int2(-1, 0), new int2(0, -1) })
                        if (tr.Walkable(c + d)) { best = c + d; break; }
                    to = best;
                }
                else if (parts.Length >= 4 && int.TryParse(parts[2], out int hx) && int.TryParse(parts[3], out int hz))
                {
                    // 실기 1판 D1: the same rule as the AI's /ai tp — the nearest walkable tile within 3 of x z, and no
                    // teleport without one (the host sent to (-40,24), a wall tile, was killed by the game's stuck resolve)
                    int2 aim = new int2(hx, hz);
                    int2 ok = AITestControl.NearestWalkable(server, aim, false, out bool walk);
                    if (!walk)
                    {
                        AIPlayerSpikeMod.Log($"TEST-ONLY hostto: refused: no walkable tile within {AITestRules.TeleportNear} of ({hx},{hz})");
                        AIPlayerSpikeMod.Reply($"[시험용] 호스트 순간이동 안 함: ({hx},{hz}) 주변 {AITestRules.TeleportNear}칸 안에 걸을 수 있는 칸이 없음(벽 속이거나 아직 읽지 않은 곳)");
                        break;
                    }
                    if (math.any(ok != aim)) AIPlayerSpikeMod.Log($"TEST-ONLY hostto: ({hx},{hz}) is not walkable; the nearest walkable tile ({ok.x},{ok.y}) is taken");
                    to = ok;
                }
                else { AIPlayerSpikeMod.Reply("사용법: /ai hostto ai · /ai hostto x z (x z 주변 3칸 안의 걸을 수 있는 칸으로, 없으면 안 감)"); break; }
                var pc = Manager.main != null ? Manager.main.player : null;
                if (pc == null) { AIPlayerSpikeMod.Reply("[시험용] 호스트 플레이어를 찾지 못함"); break; }
                float3 before = HostPosition(server, player);
                pc.QueueInputAction(new UIInputActionData { action = UIInputAction.Teleport, position = to });
                AIPlayerSpikeMod.Log($"TEST-ONLY hostto: host teleport queued from ({before.x:F1},{before.z:F1}) to ({to.x:F1},{to.y:F1}) via PlayerController.QueueInputAction(UIInputAction.Teleport)");
                AIPlayerSpikeMod.Reply($"[시험용] 호스트 순간이동 요청 ({to.x:F0},{to.y:F0}), 약 6초");
                break;
            }
            case "plan":
            {
                // TEST ONLY: plan a tunnel without digging; optional assumed damage to exercise tool-short avoidance.
                if (parts.Length >= 4 && int.TryParse(parts[2], out int x) && int.TryParse(parts[3], out int z))
                {
                    int dmg = parts.Length >= 5 && int.TryParse(parts[4], out int d) ? d : -1;
                    var plan = AITunnel.Plan(server, player, new int2(x, z), out string why, dmg);
                    if (plan == null)
                    {
                        AIPlayerSpikeMod.Log($"TEST-ONLY plan to ({x},{z}) dmg={dmg}: none: {why}");
                        AIPlayerSpikeMod.Reply($"[시험용] 계획 없음: {why}");
                    }
                    else
                    {
                        var ps = new List<string>();
                        foreach (var t in plan.path) ps.Add($"{t.x},{t.y}");
                        AIPlayerSpikeMod.Log($"TEST-ONLY plan to ({x},{z}) dmg={plan.damage} ({plan.damageNote}): path {plan.path.Count}, walls {plan.walls.Count} [{plan.WallSummary()}], hits {plan.totalHits}, tool-short avoided {plan.toolShortSeen} (e.g. {plan.toolShortExample}); path=[{string.Join(" ", ps)}]");
                        AIPlayerSpikeMod.Reply($"[시험용] 계획: 길 {plan.path.Count}칸, {plan.BlockSummary()}, 도구 부족 벽 {plan.toolShortSeen}개 피함, 가정 피해 {plan.damage}");
                    }
                }
                else AIPlayerSpikeMod.Reply("사용법: /ai plan x z [가정 피해]");
                break;
            }
            case "mem":
            case "기억":
                AIPlayerSpikeMod.Reply($"AI 탐색 기억: {AIMemory.Summary()}");
                AIPlayerSpikeMod.Log($"MEMORY summary: {AIMemory.Summary()}");
                AIPlayerSpikeMod.Log($"MEMORY finds: {AIMemory.FindsStatus()}");   // 희귀 자연 채집물: the scan's cost (memory.finds) for the measure
                break;
            case "where":
                TestOnlyWhere(server, player);
                break;
            case "rprobe":
                // TEST ONLY (원거리 R0 측정, 2026-11-23): drive a HELD member for the ranged measurements (AIRangeProbe)
                AIRangeProbe.Command(server, player, parts);
                break;
            case "arena":
                AIArena.Command(server, player, parts);
                break;
            case "placetile":
            case "placetilearea":
            case "removetile":
            case "removetilearea":
            case "spawn":
                // TEST ONLY (치트명령-이식): build test sites - tiles and objects, adapted from ChatCommands (AITestWorldEdit)
                AITestWorldEdit.Command(server, player, arg, parts);
                break;
            case "chestscan":
            {
                // TEST ONLY (치트모드-전투보완 9): every chest within the radius of the AI is remembered as if the AI had
                // opened it now (AIBase.NoteOpened: slots, free slots, contents) — in view or not, no walking, no chest UI.
                // For scenes that need many chests with known contents (a spawned or freshly placed chest has none).
                if (parts.Length > 3 || !AITestRules.Radius(parts.Length == 3 ? parts[2] : null, out float cr)) { AIPlayerSpikeMod.Reply("[시험용] 사용법: /ai <멤버> chestscan [반경 1~200, 기본 25]"); break; }
                var emc2 = server.EntityManager; float3 cme = Pos(server, player);
                // 실기 1판 D4: the counts apart — found / newly remembered / already remembered and read again (a chest in
                // view is remembered as "seen" within a second, so "new" alone was 0 for chests whose contents were first
                // read by this scan). What was remembered before the scan, by tile:
                var tally = new AITestRules.ChestScanTally(); var at = new List<string>();
                var was = new Dictionary<int2, (ObjectID id, bool opened)>();
                foreach (var c in AIBase.OwnChests()) was[c.tile] = (c.id, c.openedUnix > 0);
                using (var q = emc2.CreateEntityQuery(ComponentType.ReadOnly<InventoryAutoTransferEnabledCD>(), ComponentType.ReadOnly<LocalTransform>()))
                using (var ents = q.ToEntityArray(Allocator.Temp))
                    foreach (var e in ents)
                    {
                        if (e == player || emc2.HasComponent<PlayerGhost>(e)) continue;
                        float3 cp = emc2.GetComponentData<LocalTransform>(e).Position;
                        if (math.distance(cp.xz, cme.xz) > cr) continue;
                        tally.Container();
                        var m = AIBase.NoteOpened(server, e);
                        if (m == null) continue;   // not a chest (a station with an inventory, a locked container …)
                        bool known = was.TryGetValue(m.tile, out var w) && w.id == m.id;
                        tally.Chest(known, known && w.opened);
                        if (at.Count < 8) at.Add($"({m.tile.x},{m.tile.y}) {m.id} {m.slots - m.free}/{m.slots}");
                    }
                AIPlayerSpikeMod.Log($"TEST-ONLY chestscan radius={cr:F1} {tally.LogText} first=[{string.Join(" | ", at)}]");
                AIPlayerSpikeMod.Reply($"[시험용] {AIAgent.Cur.Name} 반경 {cr:F0}칸: {tally.ReplyText}");
                break;
            }
            case "maintcost":
            {
                // TEST ONLY (치트모드-전투보완 9): the game's repair / reinforce / upgrade cost of the item in a slot (AIMaintenance.ReadCosts)
                var mw = new List<string>(); for (int i = 2; i < parts.Length; i++) mw.Add(parts[i]);
                if (!AITestRules.ParseMaintCost(mw, out int ms, out string mm)) { AIPlayerSpikeMod.Reply("[시험용] 사용법: /ai <멤버> maintcost <slot> [repair|reinforce|upgrade] (기본 upgrade)"); break; }
                string text = AIMaintenance.TestOnlyCost(server, player, ms, mm, out string mlog);
                AIPlayerSpikeMod.Log("TEST-ONLY maintcost " + mlog);
                AIPlayerSpikeMod.Reply("[시험용] " + text);
                break;
            }
            case "salvput":
            {
                // TEST ONLY (분해대 되찾기 실기 꾸밈, 2026-11-26): the bag slot's item put into the nearest salvage station in reach, no salvage
                // request — the "put and left there" record (AIMaintenance.TestPut.cs). The code's take back may start at the next step
                // boundary; AIPlayers/salvtake.off holds it while a scene is set up
                if (parts.Length == 3 && int.TryParse(parts[2], out int ss) && ss >= 0) StartSkill(server, player, new SalvagePutTestSkill(ss), now);
                else AIPlayerSpikeMod.Reply("[시험용] 사용법: /ai <멤버> salvput <가방 칸> — 분해대 2칸 안에 서서; 그 칸 물건을 분해대 빈칸에 넣기만 함(분해 요청 없음)");
                break;
            }
            case "maintlost":
            {
                string mode = parts.Length >= 3 ? parts[2] : "empty";
                string text = AIMaintenance.TestOnlyCorruptPending(server, player, out string mlog, mode);
                AIPlayerSpikeMod.Log("TEST-ONLY maintlost " + mlog);
                AIPlayerSpikeMod.Reply("[시험용] " + text);
                break;
            }
            case "nodeath":
            case "invincible":
                // TEST ONLY (치트모드-전투보완 1): never down / no damage (AITestControl)
            case "hold":
            case "tp":
                // TEST ONLY (치트명령-이식 추가 범위): freeze calls and automatic actions / teleport (AITestControl)
                AITestControl.Command(server, player, arg, parts);
                break;
            case "bossstate":
            {
                BossCombatStatus bs;
                bool hasStatus = parts.Length >= 3
                    ? AICombatBossRead.TryGetActiveBossStatusForAgent(parts[2], out bs)
                    : AICombatBossRead.TryGetActiveBossStatus(out bs);
                bool hasEntry = AICombatBossRead.TryGetBossEntryTile(out var be);
                float potCd = AICombatBossRead.HealingPotionCooldownLeft(server, player);
                string msg = hasStatus
                    ? $"status=1 boss={bs.BossName}({(int)bs.BossId}) hp={bs.Hp}/{bs.MaxHp}({bs.HpPct:F2}) elapsed={bs.ElapsedSec:F1}s pots={bs.InstantHealPotionsLeft} potCd={potCd:F2}s downs={bs.ConsecutiveDowns} src={bs.AllowSource} inArena={bs.InArena} arena=({bs.ArenaTile.x},{bs.ArenaTile.y}) hasEntry={bs.HasEntryTile} entry=({bs.EntryTile.x},{bs.EntryTile.y}) apiEntry={hasEntry}({be.x},{be.y})"
                    : $"status=0 potCd={potCd:F2}s apiEntry={hasEntry}({be.x},{be.y})";
                AIPlayerSpikeMod.Log("TEST-ONLY bossstate " + msg);
                AIPlayerSpikeMod.Reply("[시험용] bossstate " + msg);
                break;
            }
            case "bossretreat":
            {
                string why = parts.Length >= 3 ? string.Join(" ", parts, 2, parts.Length - 2) : "testcmd";
                bool ok = AICombatBossRead.MarkExplicitRetreat(why);
                AIPlayerSpikeMod.Log($"TEST-ONLY bossretreat ok={ok} why={why}");
                AIPlayerSpikeMod.Reply($"[시험용] bossretreat ok={ok} why={why}");
                break;
            }
            case "buff":
            {
                // TEST ONLY: give the AI a condition the way the game does (NewConditionsBuffer, e.g. AttackSystem.cs:1231),
                // to check that motion boundaries follow the real swing speed: /ai buff MeleeAttackSpeedIncrease 500 30
                if (parts.Length < 4 || !Enum.TryParse(parts[2], out ConditionID cond) || !int.TryParse(parts[3], out int val)) { AIPlayerSpikeMod.Reply("사용법: /ai buff <ConditionID> <값> [초]"); break; }
                float dur = parts.Length >= 5 && float.TryParse(parts[4], out float dd) ? dd : 30f;
                var emc = server.EntityManager;
                if (!emc.HasBuffer<NewConditionsBuffer>(player)) { AIPlayerSpikeMod.Reply("[시험용] 조건 버퍼 없음"); break; }
                emc.GetBuffer<NewConditionsBuffer>(player).Add(new NewConditionsBuffer { conditionData = new ConditionData { conditionID = cond, value = val, duration = dur, valueMultiplier = 1f } });
                AIPlayerSpikeMod.Log($"TEST-ONLY buff: {cond} value {val} for {dur:F0}s added to the AI (NewConditionsBuffer)");
                AIPlayerSpikeMod.Reply($"[시험용] {AIAgent.Cur.Name}에게 {cond} {val} {dur:F0}초");
                break;
            }
        }
    }

    // TEST ONLY (hp onehit, 2d-1a 재실기 3): a kind's one hit on me as the combat script reckons it (AICombatRules.Of ->
    // AICombatFacts.Taken), from the game facts' damage as AICombatSense.KindOf reads it (melee damage; for the charge body's
    // kind, its charge damage) and my condition effects now. The running entity's own melee field is not read (none is
    // made yet): for a melee kind the fight may count that instead. false = no damage in the facts.
    private static bool TestOneHit(World server, Entity player, ObjectID kind, int maxHp, float now, out CombatHitTaken t, out string why)
    {
        t = default; why = "";
        if (AIGameFacts.Monster((int)kind, 0, out var gm) != GameFactsHit.Found || gm == null) { why = "게임 자료에 없는 적"; return false; }
        // TPC 실기 결함 5 (2026-11-23): the same one-hit sources as the script (AICombatRules.TakenIn: the melee data, the charge
        // body's window, the kind's largest record damage — a melee + ranged Shaman counts its range 102, not its melee 77)
        var ti = AICombatFacts.TakenInFromFacts(gm, kind.ToString());
        if (ti.Data <= 0 && ti.KindData <= 0) { why = "게임 자료에 피해 없음"; return false; }
        ti.Me = AICombatRules.MyEffects(server, player, now); ti.MyMaxHp = maxHp; ti.DotSeen = AICombatSense.Cur.DotSeen;   // ace247e3 결함 1: the same burn as the script
        t = AICombatFacts.Taken(ti, CombatScriptParams.Default);
        if (t.Src != "calc") { why = $"셈 값 없음({t.Src})"; return false; }
        return true;
    }

    // TEST ONLY (wait onehit, 2d-1a 재실기 4): the health now and the kind's one-hit-down health with my armour now — the same
    // reckoning as "hp onehit" (TestOneHit, AITestRules.OneHitHp); note = the words of the log line. The caller is in the
    // member's scope (AIAgent.Enter: the rules' effects cache and the combat sense are per member).
    internal static bool TestOneHitNow(World server, Entity player, ObjectID kind, float now, out int health, out int target, out string note, out string why)
    {
        health = 0; target = 0; note = ""; why = "";
        var em = server.EntityManager;
        if (!em.HasComponent<HealthCD>(player)) { why = "체력을 읽을 수 없음"; return false; }
        var h = em.GetComponentData<HealthCD>(player);
        int max = em.HasBuffer<SummarizedConditionEffectsBuffer>(player) ? h.GetMaxHealthWithConditions(em.GetBuffer<SummarizedConditionEffectsBuffer>(player, true)) : h.maxHealth;
        health = h.health;
        if (!TestOneHit(server, player, kind, max, now, out CombatHitTaken t, out why)) return false;
        if ((target = AITestRules.OneHitHp(t, max)) <= 0) { why = $"셈 값 없음({t.Src})"; return false; }
        note = $"onehit {kind}: oneHit={t.OneHit}({t.Src}; base {t.Base} {t.BaseSrc}, armor {t.ArmorValue}, taken {t.Min}~{t.Max}) max={max}";
        return true;
    }

    // TEST ONLY: set the health as "hp N" does (the set health is not a hit for the combat script)
    internal static void TestSetHp(World server, Entity player, int hp)
    {
        var em = server.EntityManager;
        var h = em.GetComponentData<HealthCD>(player);
        h.health = hp;
        em.SetComponentData(player, h);
        AICombatSense.NoteTestHp(hp);
        AIBrain.TestHpBaseline(hp);
        AIVitals.TestHpBaseline(hp);   // 재실기 5 후속 (live-2d1a-5 '체력이 줄어듦(-6)'): nor a hurt in the vitals' history
    }

    // TEST ONLY (to find a target for the live attack test; not a skill, not what the AI knows): nearest enemies
    // anywhere on the server, ignoring vision.
    private static void TestOnlyWhere(World server, Entity player)
    {
        var em = server.EntityManager;
        float3 me = Pos(server, player);
        var list = new List<(float d, string s)>();
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<EnemyCD>(), ComponentType.ReadOnly<HealthCD>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
        {
            foreach (var e in ents)
            {
                var h = em.GetComponentData<HealthCD>(e);
                if (h.health <= 0) continue;
                float3 p = em.GetComponentData<LocalTransform>(e).Position;
                var id = em.HasComponent<ObjectDataCD>(e) ? em.GetComponentData<ObjectDataCD>(e).objectID : ObjectID.None;
                float d = math.distance(p.xz, me.xz);
                list.Add((d, $"{id} ({p.x:F1},{p.z:F1}) d={d:F1} hp={h.health}"));
            }
        }
        list.Sort((a, b) => a.d.CompareTo(b.d));
        var top = new List<string>();
        for (int i = 0; i < list.Count && i < 6; i++) top.Add(list[i].s);
        AIPlayerSpikeMod.Log($"TEST-ONLY where: {list.Count} live enemies on server; nearest: {string.Join(" | ", top)}");
        AIPlayerSpikeMod.Reply($"[시험용] 서버 전체 적 {list.Count}: {(top.Count > 0 ? top[0] : "-")}");
    }

    // TEST ONLY (diagnosis of mining far from the host; not what the AI knows): tile entities and area-loading
    // radii around the AI and the host, and wall kinds by damage reduction.
    private static void TestOnlyTiles(World server, Entity player)
    {
        var em = server.EntityManager;
        float3 me = Pos(server, player);
        float3 host = HostPosition(server, player);
        string Keep(Entity e)
        {
            if (!em.HasComponent<KeepAreaLoadedCD>(e)) return "none";
            var k = em.GetComponentData<KeepAreaLoadedCD>(e);
            return $"keep={k.KeepLoadedRadius} start={k.StartLoadRadius} immediate={k.ImmediateLoadRadius}";
        }
        Entity hostE = Entity.Null;
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<PlayerGhost>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
            foreach (var e in ents) if (e != player) { hostE = e; break; }
        int total = 0, nearAi = 0, nearHost = 0, anyNearAi = 0;
        float nearest = float.MaxValue, farFromHost = 0f;
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<TileCD>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
        {
            foreach (var e in ents)
            {
                float3 p = em.GetComponentData<LocalTransform>(e).Position;
                float dAi = math.distance(p.xz, me.xz), dHost = math.distance(p.xz, host.xz);
                if (dAi <= 6f) anyNearAi++;
                if (em.GetComponentData<TileCD>(e).tileType != TileType.wall || !em.HasComponent<HealthCD>(e)) continue;
                total++;
                if (dAi <= 6f) nearAi++;
                if (dHost <= 6f) nearHost++;
                nearest = math.min(nearest, dAi);
                farFromHost = math.max(farFromHost, dHost);
            }
        }
        var tr = new AITileReader(server);
        int wallsAroundAi = 0;
        int2 c = TileOf(me);
        for (int x = -6; x <= 6; x++) for (int z = -6; z <= 6; z++) if (tr.HasWall(c + new int2(x, z), out _, out _, out _)) wallsAroundAi++;
        var hard = new List<string>();
        for (int ts = 0; ts < 160; ts++)
        {
            if (!AIWallData.TryGet(server, ts, out int hp, out int red, out ObjectID obj)) continue;
            if (red >= 15) hard.Add($"{(PugTilemap.Tileset)ts}:{obj} hp={hp} red={red}");
        }
        int est = AIWallData.EstimateMiningDamage(server, player, out int eff);
        AIPlayerSpikeMod.Log($"TEST-ONLY tiles: ai=({me.x:F1},{me.z:F1}) host=({host.x:F1},{host.z:F1}) dist={math.distance(me.xz, host.xz):F1}; server PlayerGhost.cameraPosition ai={(em.HasComponent<PlayerGhost>(player) ? em.GetComponentData<PlayerGhost>(player).cameraPosition.ToString() : "?")} host={(hostE != Entity.Null && em.HasComponent<PlayerGhost>(hostE) ? em.GetComponentData<PlayerGhost>(hostE).cameraPosition.ToString() : "?")}; ai KeepAreaLoaded {Keep(player)} AreaLoaded={em.HasComponent<AreaLoadedCD>(player)}; host KeepAreaLoaded {(hostE == Entity.Null ? "?" : Keep(hostE))}; wall tile entities total={total} within6(ai)={nearAi} within6(host)={nearHost} nearestToAi={(nearest == float.MaxValue ? -1 : nearest):F1} farthestFromHost={farFromHost:F1}; any TileCD entities within6(ai)={anyNearAi}; wall tiles in map within6(ai)={wallsAroundAi}; est damage {est}; walls with reduction>=15: [{string.Join(" | ", hard)}]");
        AIPlayerSpikeMod.Reply($"[시험용] 벽 타일 엔티티: AI 주변 {nearAi} (지도 벽 {wallsAroundAi}), 호스트 주변 {nearHost}, 전체 {total}, 호스트에서 가장 먼 것 {farFromHost:F0}칸");
    }

    public static bool IsSkillCommand(string arg)
    {
        switch (arg)
        {
            case "look": case "보기": case "inv": case "가방": case "goto": case "가기": case "mine": case "캐기":
            case "stop": case "멈춤": case "walktest": case "where": case "goal": case "목표":
            case "dig": case "파기": case "mem": case "기억": case "tiles": case "plan": case "hostto": case "nonew": case "heals": case "give": case "hp": case "bridge": case "craftinfo":
            case "breaktest": case "craft": case "place": case "take": case "findwall": case "rmstation": case "buff": case "arena":
            case "hunger": case "baseprobe": case "edge": case "basearea": case "baseplan":
            case "placetile": case "placetilearea": case "removetile": case "removetilearea": case "spawn":
            case "hold": case "tp":
            case "equip": case "fill": case "hand": case "nodeath": case "invincible": case "chestscan": case "maintcost": case "salvput": case "gearset": case "maintlost": case "bossstate": case "bossretreat":
            case "detonate": case "detprobe": case "rprobe": case "qsprobe":
                return true;
        }
        return false;
    }
    public static bool IsTestCommand(string arg) => Array.IndexOf(TestCommands, arg) >= 0;
    public static string TestSwitchPath => System.IO.Path.Combine(Application.persistentDataPath, "AIPlayers", "testcmds.on");
    // logbg (log-stall.md 6절 1c): the snapshot of the switch poll thread (Core/AIFileWatch.cs), not a file look on the main
    // thread (AITestControl asks once a second, the test give every 2 s, a chat command now and then); a file put in or
    // taken away is seen at most one poll round (~0.5 s) later
    public static bool TestCommandsOn { get { try { return AIFileFlags.Exists(TestSwitchPath); } catch { return false; } } }

    // 상자분류정리 K3 (3-2, HEAD 결정): the test commands /ai craft · /ai place of a chest get the same chest check as a host goal — skipped:
    // no skill, the why in this command's reply line (a status answer, not chat words of the LLM; no goal, so no report event)
    private static bool TestChestOk(World server, Entity player, ObjectID id, bool craft, int2? at)
    {
        try
        {
            if (!AIShare.IsChestItem(server, id)) return true;
            int2 t;
            if (at.HasValue) t = at.Value;
            else { var p = Pos(server, player); t = craft ? new int2(AIShare.StandingBase(p.x, p.z).X, AIShare.StandingBase(p.x, p.z).Y) : TileOf(p); }
            var d = AIShare.ChestPlaceCheckAt(server, t.x, t.y, craft, id, "test");
            if (!d.Checked) return true;
            AIPlayerSpikeMod.Log($"TEST-ONLY {AIAgent.Cur.Name}: {(craft ? "craft" : "place")} {d.Log}");
            AIShare.ChestTaken(d);   // the test command taken: the base's placing mark (review-k34 B1)
            if (d.Allow) return true;
            AIPlayerSpikeMod.Reply($"[시험용] {d.Why}");
            return false;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("test command: chest check failed (as before)", e); return true; }
    }

    // TEST ONLY /ai farm size <k> [nohold|press] (farmflow C3): starts ToolSizeSkill (below); with testcmds.on only
    public static void ToolSizeCommand(World server, Entity player, string[] parts)
    {
        if (!TestCommandsOn)
        {
            AIPlayerSpikeMod.Log("chat command '/ai farm size' refused: test-only commands are off");
            AIPlayerSpikeMod.Reply("'/ai farm size'은(는) 시험용 명령이라 꺼져 있습니다.");
            return;
        }
        if (parts.Length < 4 || !int.TryParse(parts[3], out int k)) { AIPlayerSpikeMod.Reply("사용법: /ai farm size <k> [nohold|press] — 손의(없으면 손 칸 0~9의 첫) 괭이·물뿌리개·씨앗 뿌리개를 k×k로 회전"); return; }
        string mode = parts.Length >= 5 ? parts[4].ToLowerInvariant() : "";
        StartSkill(server, player, new ToolSizeSkill(k, mode), Time.realtimeSinceStartup);
    }
}

// TEST ONLY /ai farm size <k> [nohold|press] (farmflow C3, 2026-11-15, farmrange-design-34.md 7절 C3): turns a farm tool's
// size to k by rotate presses — the body's rotate gate (AIBody.RotateBitFor, Core AIRotateGate / AIToolSize.CanRotate)
// and the asker's check by the size buffer (Core AIToolSize.Turner: FARM TOOL lines). The tool: the hand's item when it
// is a hoe / water can / seeder, else the first of those in hotbar slots 0-9 (held first: the gate waits for the server's
// hand). nohold: the hand is not changed (seeds in the hand: the body never sends, drops the press after 2.5 s, the run
// fails with that); press: one use press of the tool on the tile below first (0.3 s held aim, Press 0.12 s), then the size
// at once — the tool's cooldown drops the first rotate (N1: lost, sent again). The asker knows no last press here
// (lastPressAt -1), so a rotate right after a press shows the lost path. The farm skill does not turn sizes yet (C4).
// farmflow C4 (2026-11-15, farmrange-design-34.md 2.6; farmflow-c4-impl.md): the body's rotate reads of a farm press's size
// stage (FarmSkill's AIFarmSizer on Core AIToolSize.Turner), as ToolSizeSkill reads them below; here, not in AIFarm.cs (a
// generation-path file of the scene rule C)
public static class AIFarmTurn
{
    public static AIToolSize.Turner.Obs Obs(World server, int askedId, float now, float lastPressAt)
    {
        var o = new AIToolSize.Turner.Obs { now = now, nextId = AIBody.NextRotateId, lastPressAt = lastPressAt };
        o.tickRead = AIBody.ServerTickNow(server, out o.serverTick);
        o.sent = AIBody.RotateSent(askedId, out o.sentTick);
        o.dropped = AIBody.RotateDroppedWhy(askedId);
        return o;
    }
    public static void Drop(string why, float now) => AIBody.DropRotate(why, now);
}

public sealed class ToolSizeSkill : AISkill
{
    private readonly int _k;
    private readonly string _mode;
    private int _slot = -1, _askedId;
    private ObjectID _tool = ObjectID.None;
    private AIToolSize.Turner _turn;
    private int _phase;          // press mode: 0 the aim held, 1 the use held, 2 the turns
    private float _phaseAt;
    private float2 _point, _face;

    public ToolSizeSkill(int k, string mode) { _k = k; _mode = mode ?? ""; Name = "도구 크기 시험"; string rawKey = "toolsize:" + k; SetWorkKey(rawKey, FailureWorkKeyFact.Named(rawKey, "toolsize:#")); }

    private static bool Tool(World w, Entity p, int slot, out AIFarm.ToolRange r)
    {
        r = default;
        if (slot < 0 || slot > 9 || !AIInventory.Read(w, p, slot, out var item) || item.objectID == ObjectID.None) return false;
        r = AIFarm.ReadToolRange(w, p, item);
        return r.Read;
    }

    public override bool Start(World server, Entity player, float now)
    {
        int hand = AIBody.HeldSlot;
        AIFarm.ToolRange r;
        if (Tool(server, player, hand, out r)) _slot = hand;
        else for (int i = 0; i < 10; i++) if (Tool(server, player, i, out r)) { _slot = i; break; }
        if (_slot < 0) { Status = SkillStatus.Failed; SetFailure(FailureReasonFact.Fixed("손 칸(0~9)에 괭이·물뿌리개·씨앗 뿌리개가 없음", "손 칸(#~#)에 괭이·물뿌리개·씨앗 뿌리개가 없음")); return false; }
        AIInventory.Read(server, player, _slot, out var item); _tool = item.objectID;
        if (r.Max <= 1 || !r.Resizable) { Status = SkillStatus.Failed; SetFailure(FailureReasonFact.Fixed($"{_tool}은(는) 크기를 바꿀 수 없음(최대 {r.Max})", $"{_tool}은(는) 크기를 바꿀 수 없음(최대 #)")); return false; }
        if (_k < 1 || _k > r.Max) { Status = SkillStatus.Failed; SetFailure(FailureReasonFact.Fixed($"{_tool}의 크기는 1~{r.Max}", $"{_tool}의 크기는 #~#")); return false; }
        _turn = new AIToolSize.Turner(_k, r.Max);
        _phase = _mode == "press" ? 0 : 2; _phaseAt = now;
        float3 me = AIBody.Pos(server, player);
        _point = (float2)AIBody.TileOf(me) + new float2(0f, -1f); _face = new float2(0f, -1f);
        string line = $"FARM TOOL: /ai farm size {_k}{(_mode != "" ? " " + _mode : "")}: {_tool} in slot {_slot} ({r}), hand slot {hand}{(_mode == "nohold" ? " kept" : "")}";
        AIPlayerSpikeMod.Log(line);
        Facts.Add($"{_tool} 손 칸 {_slot}: {r}");
        return true;
    }

    public override BodyInput Tick(World server, Entity player, float now)
    {
        int hold = _mode == "nohold" ? -1 : _slot;
        if (_phase == 0)
        {
            if (now - _phaseAt < 0.3f) return new BodyInput { slot = hold, face = _face, aim = true, hasPoint = true, point = _point };
            _phase = 1; _phaseAt = now;
        }
        if (_phase == 1)
        {
            if (now - _phaseAt < AIFarmFlow.Press) return new BodyInput { slot = hold, face = _face, aim = true, hasPoint = true, point = _point, secondary = true };
            _phase = 2;
            AIPlayerSpikeMod.Log($"FARM TOOL: pressed {_tool} once at ({(int)_point.x},{(int)_point.y}); the size right after it (the cooldown drops a rotate)");
        }
        bool read = AIInventory.Read(server, player, _slot, out var item) && item.objectID == _tool;
        var r = read ? AIFarm.ReadToolRange(server, player, item) : default;
        var o = new AIToolSize.Turner.Obs { now = now, read = read && r.Read, var = r.Var, resizable = r.Resizable, nextId = AIBody.NextRotateId, lastPressAt = -1f };
        o.tickRead = AIBody.ServerTickNow(server, out o.serverTick);
        o.sent = AIBody.RotateSent(_askedId, out o.sentTick);
        o.dropped = AIBody.RotateDroppedWhy(_askedId);
        var st = _turn.Next(o);
        if (!string.IsNullOrEmpty(st.Log)) AIPlayerSpikeMod.Log(st.Log);
        if (st.Drop) AIBody.DropRotate("크기가 이미 맞음", now);
        string tally = $"회전 {_turn.Asked}번: 됨 {_turn.Applied}, 잃음 {_turn.Lost}, 이상 {_turn.Odd}";
        switch (st.Kind)
        {
            case AIToolSize.Turner.Kind.Ask:
                _askedId = st.Id;
                return new BodyInput { slot = hold, rotatePress = st.Id, rotateTool = (int)_tool };
            case AIToolSize.Turner.Kind.Reached: return Finish(SkillStatus.Done, $"{_tool} 크기 {_k}x{_k} ({tally})");
            case AIToolSize.Turner.Kind.Failed: return Finish(SkillStatus.Failed, FailureReasonFact.Fixed($"{_tool} 크기 {_k}에 닿지 못함: {st.Why} ({tally})", $"{_tool} 크기 #에 닿지 못함: {st.Why} (회전 #번: 됨 #, 잃음 #, 이상 #)"));
        }
        return new BodyInput { slot = hold };
    }
}
