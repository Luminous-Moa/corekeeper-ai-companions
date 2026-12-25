// AITestRules — the Unity-free parts of the TEST ONLY commands (치트모드-전투보완 2026-11-10; session 코어키퍼-AI-캐릭터,
// work/2026-11/2026-11-10-치트모드-전투보완/2-설계.md). Checked offline by Tools/core-tests (group TC). The commands
// themselves (AITestWorldEdit, AITestControl, AITestGear, AITestScript, AIArena) read and write the game.
using System;
using System.Collections.Generic;

public static class AITestRules
{
    // ------------------------------------------------------------------ 8. wall placing (placetile / placetilearea)

    // A wall is not placed on a tile a player (AI or host) stands on, nor on the eight tiles around it: the game's
    // ResolveStuckPositionSystem kills a body left inside a collider with no walked tile free within 10.
    public static bool NearPlayer(int x, int z, IList<(int x, int z)> players)
    {
        if (players == null) return false;
        for (int i = 0; i < players.Count; i++)
            if (Math.Abs(players[i].x - x) <= 1 && Math.Abs(players[i].z - z) <= 1) return true;
        return false;
    }

    // "placetilearea … ring": only the outline of the rectangle lo..hi.
    public static bool OnRing(int x, int z, int loX, int loZ, int hiX, int hiZ)
    {
        if (x < loX || x > hiX || z < loZ || z > hiZ) return false;
        return x == loX || x == hiX || z == loZ || z == hiZ;
    }

    // Tiles of the outline of lo..hi (the whole rectangle when it is at most 2 wide or high).
    public static long RingTiles(int loX, int loZ, int hiX, int hiZ)
    {
        long w = (long)hiX - loX + 1, h = (long)hiZ - loZ + 1;
        if (w <= 0 || h <= 0) return 0;
        return w <= 2 || h <= 2 ? w * h : w * h - (w - 2) * (h - 2);
    }

    // ------------------------------------------------------------------ 5. gear and bag (give / equip / hp)

    // The arguments of "give <ObjectID> [count] [slot=N] [lvl=N] [dur=N]" and "equip <ObjectID> [lvl=N] [dur=N]".
    // -1 = not given (Count: HasCount).
    public struct ItemArgs { public string Item; public int Count; public bool HasCount; public int Slot, Level, Durability; public bool Plain => !HasCount && Slot < 0 && Level < 0 && Durability < 0; }

    // words = the words after the command word. give: a bare number is the count and slot= is allowed.
    public static bool ParseItemArgs(IList<string> words, bool give, out ItemArgs a, out string error)
    {
        a = new ItemArgs { Slot = -1, Level = -1, Durability = -1, Count = 1 };
        error = null;
        if (words == null || words.Count == 0 || words[0].IndexOf('=') >= 0) { error = "물품 이름(ObjectID)이 없음"; return false; }
        a.Item = words[0];
        for (int i = 1; i < words.Count; i++)
        {
            string w = words[i];
            int eq = w.IndexOf('=');
            if (eq < 0)
            {
                if (!give || a.HasCount || !int.TryParse(w, out int n) || n < 1) { error = $"모르는 낱말 '{w}'"; return false; }
                a.Count = n; a.HasCount = true;
                continue;
            }
            string key = w.Substring(0, eq).ToLowerInvariant();
            if (!int.TryParse(w.Substring(eq + 1), out int v) || v < 0) { error = $"'{w}'의 값은 0 이상의 수여야 함"; return false; }
            if (key == "slot" && give && a.Slot < 0) a.Slot = v;
            else if (key == "lvl" && a.Level < 0) a.Level = v;
            else if (key == "dur" && a.Durability < 0) a.Durability = v;
            else { error = $"모르거나 두 번 쓴 인자 '{w}'"; return false; }
        }
        return true;
    }

    // "hp N" / "hp full": the health to set. max = the max health with conditions (the well-fed bonus, gear).
    // "hp down" / "hp 쓰러짐" (무덤 장면 v2, grave-scene-v2.md 2절): 0, so the game's own death path runs
    // (CheckForDeadPlayerSystem: health <= 0). "hp 0" and below stay 1 (the floor of hp N is unchanged).
    public static bool HpTarget(string word, int max, out int hp)
    {
        hp = 0;
        if (string.IsNullOrEmpty(word)) return false;
        if (word.Equals("full", StringComparison.OrdinalIgnoreCase) || word == "가득") { hp = Math.Max(1, max); return true; }
        if (IsHpDown(word)) { hp = 0; return true; }
        if (!int.TryParse(word, out int v)) return false;
        hp = Math.Max(1, Math.Min(v, Math.Max(1, max)));
        return true;
    }

    public static bool IsHpDown(string word) => word != null && (word.Equals("down", StringComparison.OrdinalIgnoreCase) || word == "쓰러짐");

    // "hp onehit <kind>" (2d-1a 재실기 3, live-2d1a-3: the armour read 41, not the scene's 34, so "hp 35" left two hits to
    // take and no health leave): the health at which the combat script's one-hit-down rule holds against that kind NOW —
    // the kind's one hit as the rules reckon it (AICombatFacts.Taken: its damage through my armour, the spread's high end).
    // hitsICanTake = 1 then, and of the spread only a hit at its very top downs me (the highest health that still leaves).
    // 0 = no reckoned hit (unknown damage, or only a seen one): the command refuses rather than guess.
    public static int OneHitHp(in CombatHitTaken t, int max) => t.Src != "calc" || t.OneHit <= 0 ? 0 : Math.Max(1, Math.Min(t.OneHit, Math.Max(1, max)));
    // 원거리 R2: n of that one hit (the hits I can take = n), at most the max
    public static int OneHitHpTimes(int oneHitHp, int n, int max) => oneHitHp <= 0 ? 0 : Math.Max(1, Math.Min(Math.Max(1, max), oneHitHp * Math.Max(1, n)));
    public static bool IsOneHit(string word) => word != null && (word.Equals("onehit", StringComparison.OrdinalIgnoreCase) || word == "한대");

    // 재실기 5 후속 (live-2d1a-5: 'SELF-DEFENCE start: 체력이 줄어듦(-6)' at the hold off in 9/9 low·rest rounds — wait onehit's
    // second lowering 35 -> 29 was still inside the vitals' 1.5 s look): a test health set (hp N / hp full / hp onehit, wait
    // onehit's lowering; not hp down) is no hit for the vitals either. Every health sample of the history taken before it
    // reads the set health, so a look over the last seconds (AIBaseGuard.HurtWithin / HpChangeWithin) finds no loss from it;
    // a real hit after it still shows. setHpAt(i, hp) writes sample i (0 = oldest).
    public static void TestHpRebase(int count, Action<int, int> setHpAt, int hp)
    {
        for (int i = 0; i < count; i++) setHpAt(i, hp);
    }

    // "arena foehp <N>" (2d-1a 재실기 3, cs-brute-narrow): the health given to the living enemies the test made (1..FoeHpMax)
    public const int FoeHpMax = 100000;
    public static bool FoeHp(string word, out int hp) => int.TryParse(word, out hp) && hp >= 1 && hp <= FoeHpMax;

    // "hp down": why it is not done, or null. nodeath (CheatDeath) and invincible are test states meant to keep the
    // member up, so a forced down under them is refused rather than fought; health already <= 0 = already down (the mod
    // counts a down only on the step from > 0 to <= 0, AICombat vitals).
    public static string HpDownRefusal(bool noDeath, bool invincible, int health)
    {
        if (noDeath) return "nodeath 켜져 있음";
        if (invincible) return "invincible 켜져 있음";
        if (health <= 0) return "이미 쓰러져 있음(체력 0)";
        return null;
    }

    // equip: the gear slot for an item of this ObjectType among the wearable slots (vanity slots are never taken): the
    // first empty slot of that kind (ring1 before ring2, pouch1..4), else the first of that kind. -1 = no such slot.
    public static int EquipSlot(string itemType, IList<(string name, string type, bool empty)> gear)
    {
        int first = -1;
        for (int i = 0; gear != null && i < gear.Count; i++)
        {
            if (gear[i].type != itemType || gear[i].name.StartsWith("vanity", StringComparison.Ordinal)) continue;
            if (gear[i].empty) return i;
            if (first < 0) first = i;
        }
        return first;
    }

    // equip: armor, accessories and the off hand are written into the slot (the game sums worn conditions from the slot
    // buffer itself); every other gear slot (bag, pouch, lantern, pet) goes by give + the game's own swap request.
    public static bool EquipWritesSlot(string slotName)
    {
        switch (slotName)
        {
            case "head": case "chest": case "legs": case "necklace": case "ring1": case "ring2": case "offhand": return true;
        }
        return false;
    }

    // ------------------------------------------------------------------ 4. the upper LLM switch

    // Off when the command (/ai upper off) or the file (AIPlayers/upper.off) says so — only while testcmds.on exists:
    // without the test switch the upper LLM is always on (normal play is never changed by a left-over state).
    public static bool UpperOff(bool testSwitch, bool commandOff, bool fileOff)
    {
        return testSwitch && (commandOff || fileOff);
    }

    // ------------------------------------------------------------------ 3. keeping the arena (arena keep / clear)

    public const float KeepDefaultRadius = 25f, KeepMaxRadius = 200f, KeepInterval = 0.75f;

    // arena keep: an enemy inside the radius goes unless the test made it (spawn / arena spawn) or it is a boss.
    public static bool KeepRemoves(bool madeByTest, bool boss, float distance, float radius)
    {
        return !madeByTest && !boss && distance <= radius;
    }

    // The optional radius word of "arena keep on [radius]" and "arena clear [radius]": none = 25; 1..200.
    public static bool Radius(string word, out float radius)
    {
        radius = KeepDefaultRadius;
        if (string.IsNullOrEmpty(word)) return true;
        if (!float.TryParse(word, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float r) || !(r >= 1f && r <= KeepMaxRadius)) return false;
        radius = r;
        return true;
    }

    // "arena keep on [radius]" / "arena keep off": words = the words after "keep".
    public static bool ParseKeep(IList<string> words, out bool on, out float radius)
    {
        on = false; radius = KeepDefaultRadius;
        if (words == null || words.Count == 0) return false;
        string w = words[0].ToLowerInvariant();
        if (w == "off" || w == "끔") return words.Count == 1;
        if (w != "on" && w != "켬") return false;
        on = true;
        return words.Count == 1 || words.Count == 2 && Radius(words[1], out radius);
    }

    // ------------------------------------------------------------------ 1. no death / no damage (nodeath, invincible, hostsafe)

    // nodeath: ConditionID.CheatDeath value 100 (the game then sets the health back to 20 % of the max whenever it
    // would reach 0, PlayerController.DealDamageToPlayer). Given with a short duration and given again every second:
    // a condition with no duration would stay in the character's save.
    public const int NoDeathValue = 100;
    public const float NoDeathSeconds = 3f, NoDeathRefresh = 1f;

    public static bool RefreshDue(float last, float now, float interval = NoDeathRefresh)
    {
        return now - last >= interval;
    }

    // The on / off word of a state that stays on (no word is not a toggle: the scripts say what they mean).
    public static bool OnOff(string word, out bool on)
    {
        on = false;
        if (string.IsNullOrEmpty(word)) return false;
        string w = word.ToLowerInvariant();
        if (w == "on" || w == "켬") { on = true; return true; }
        return w == "off" || w == "끔";
    }

    // ------------------------------------------------------------------ 2. back to the arena after a down (arena return)

    public enum ReturnStep { Wait, Ask, Arrived, GaveUp }
    public const float ReturnAskLimit = 20f, ReturnArriveLimit = 40f, ReturnRetry = 0.5f, ReturnNear = 2f;

    // One frame of the way back after the stand-up. teleporting = the player's state is (or is about to be) Teleporting;
    // near = within 2 tiles of the target; elapsed = seconds since the stand-up; tryDue = the retry time has come.
    // The teleport request is asked again every 0.5 s until the game takes it (the state right after the respawn may
    // refuse it); not taken within 20 s, or not arrived within 40 s = given up (logged).
    public static ReturnStep ReturnNext(bool teleporting, bool near, float elapsed, bool tryDue)
    {
        if (teleporting) return elapsed > ReturnArriveLimit ? ReturnStep.GaveUp : ReturnStep.Wait;
        if (near) return ReturnStep.Arrived;
        if (elapsed > ReturnAskLimit) return ReturnStep.GaveUp;
        return tryDue ? ReturnStep.Ask : ReturnStep.Wait;
    }

    // The bag is put back only when this down's own grave was found and removed (else the items would be doubled), and
    // only the slots from 10 on (the game moves those into the grave; hotbar and gear slots stay with the player).
    public const int ReturnBagFrom = 10;
    public static bool ReturnRestoresBag(bool graveFound, bool hasSnapshot)
    {
        return graveFound && hasSnapshot;
    }

    // 검수 반영 G1·G2 (2026-11-10, 4-검수.md): the frame state of the return and the choice of the grave, Unity-free.

    // The member's flags between frames (AIAgent.RetHpDown / RetDown / RetPending).
    public struct ReturnFlags { public bool HpDown, Down, Pending; }
    // What one frame does. Fell: the health reached 0 (the place is noted). Restore: the health is back (bag and grave,
    // at once). Up: the Death state is over, the way back starts. Alive: the bag and the own graves are read (never in a
    // frame with health 0, so both stay as they were before the down).
    public struct ReturnEvents { public bool Fell, Restore, Up, Alive; }

    public static ReturnEvents ReturnFrame(ref ReturnFlags s, bool hpDown, bool deathState)
    {
        var e = new ReturnEvents();
        if (s.HpDown && !hpDown) { s.HpDown = false; e.Restore = true; }
        if (hpDown && !s.HpDown) { s.HpDown = true; e.Fell = true; }
        // the body is up again (also after a stuck death, which has no health 0 and no grave): the way back starts
        if (hpDown || deathState) s.Down = true;
        else if (s.Down) { s.Down = false; s.Pending = true; e.Up = true; }
        e.Alive = !hpDown;
        return e;
    }

    // The brain makes no decision from the health coming back (the game moves the body to the respawn spot and fills
    // the health while the Death state still runs) until the arrival at the arena or the give-up. While the health is 0
    // the brain stops itself as in every down (its own down record stays). Only with testcmds.on and arena return on.
    public static bool ReturnBlocksBrain(bool testSwitch, bool arenaReturn, bool hpDown, bool down, bool pending)
    {
        return testSwitch && arenaReturn && (pending || down && !hpDown);
    }

    public enum GravePick { None, One, Unknown, Many }
    public const float ReturnGraveNear = 3f;

    // The grave of this down among the member's own graves (id, distance from where it fell): the one that was not
    // there while the member was alive (known = the own graves read before the down) and lies within 3 tiles.
    // None: no such grave. Unknown: the graves before the down were never read (turned on while down) — which grave
    // is this down's cannot be told. Many: more than one new grave. Only One is removed (index); every other case
    // leaves the graves and the bag alone.
    public static GravePick PickGrave(IList<(long id, float dist)> own, ICollection<long> known, out int index)
    {
        index = -1;
        int found = 0, near = 0;
        for (int i = 0; own != null && i < own.Count; i++)
        {
            if (!(own[i].dist <= ReturnGraveNear)) continue;
            near++;
            if (known == null || known.Contains(own[i].id)) continue;
            found++; index = i;
        }
        if (known == null) { index = -1; return near > 0 ? GravePick.Unknown : GravePick.None; }
        if (found == 1) return GravePick.One;
        index = -1;
        return found == 0 ? GravePick.None : GravePick.Many;
    }

    // ------------------------------------------------------------------ 검수 반영: small ones

    // placetile / placetilearea: the tile kinds that block a player's body — the game's TileType.IsBlockingTile()
    // (wall, thinWall, greatWall and the low colliders bigRoot, fence, water, pit; CreateMapPhysicsSystem gives each a
    // collider and ResolveStuckPositionSystem's mask 0x20101 takes all three collider layers). By the enum name.
    public static bool TileBlocksBody(string tileType)
    {
        switch (tileType)
        {
            case "wall": case "thinWall": case "greatWall": case "bigRoot": case "fence": case "water": case "pit": return true;
        }
        return false;
    }

    // fill clear: what stays in a slot the fill filled. -1 = left alone (another item now), 0 = the slot is emptied,
    // above 0 = the stack keeps that many (only what the fill put in is taken; an unstackable item goes whole).
    public static int FillClearLeft(int nowItem, int nowAmount, int filledItem, int filledAmount, bool stackable)
    {
        if (filledItem == 0 || nowItem != filledItem) return -1;
        return stackable ? Math.Max(0, nowAmount - Math.Max(0, filledAmount)) : 0;
    }

    // give / equip: lvl= and dur= are for unstackable items (a stack's variation is not a level), and lvl is at most the
    // game's max level (LevelScaling.GetMaxLevel). Null = fine, else the words after "<item>은(는) ".
    public static string ItemArgsProblem(bool stackable, ItemArgs a, int maxLevel)
    {
        if (stackable && a.Durability >= 0) return "쌓이는 물품이라 dur=를 쓸 수 없음(개수로 지정)";
        if (stackable && a.Level >= 0) return "쌓이는 물품이라 lvl=을 쓸 수 없음(레벨은 안 쌓이는 물품만)";
        if (a.Level > maxLevel) return $"lvl={a.Level}은(는) 게임의 최대 레벨 {maxLevel}을 넘음";
        return null;
    }

    // ------------------------------------------------------------------ 7. scene marks (/ai mark, "mark" script lines)

    public const string ScenePrefix = "TEST-ONLY scene ";

    // A scene name: one word of letters, digits, '_', '-' and '.', at most 40 long (it is a key=value in the log line).
    public static bool ValidSceneName(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 40) return false;
        foreach (char c in name) if (!char.IsLetterOrDigit(c) && c != '_' && c != '-' && c != '.') return false;
        return true;
    }

    // "mark begin <name>" / "mark end <name>": words = the words after "mark".
    public static bool ParseMark(IList<string> words, out bool begin, out string name)
    {
        begin = false; name = null;
        if (words == null || words.Count != 2) return false;
        string w = words[0].ToLowerInvariant();
        if (w == "begin" || w == "시작") begin = true;
        else if (w != "end" && w != "끝") return false;
        if (!ValidSceneName(words[1])) return false;
        name = words[1];
        return true;
    }

    // Tools/scene-filter.mjs uses these marks in Player.log.
    //   TEST-ONLY scene begin name=<name> wall=<yyyy-MM-ddTHH:mm:ss> tick=<server tick>
    //   TEST-ONLY scene end name=<name> wall=<...> tick=<...> dur=<seconds since its begin, -1 without one>
    public static string SceneLine(bool begin, string name, DateTime wall, long tick, float seconds)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        string head = $"{ScenePrefix}{(begin ? "begin" : "end")} name={name} wall={wall.ToString("yyyy-MM-dd'T'HH:mm:ss", inv)} tick={tick.ToString(inv)}";
        return begin ? head : head + " dur=" + seconds.ToString("F1", inv);
    }

    // ------------------------------------------------------------------ 9. chest and maintenance test commands

    // "/ai goal 정비 <repair|reinforce|upgrade|recover|salvage> [ObjectID] [slot=N] [where=station:<Facility>@x,y]": words = the words
    // after 정비 / maintain. The goal itself is the upper LLM's "maintain" step (AIMaintenance); this is only the host form.
    public static bool IsMaintainWord(string word)
    {
        return word == "정비" || word == "maintain";
    }

    public static bool ParseMaintain(IList<string> words, out string mode, out string item, out int slot, out string where, out string error)
    {
        mode = null; item = null; slot = -1; where = null; error = null;
        if (words == null || words.Count == 0) { error = "mode(repair|reinforce|upgrade|recover|salvage)가 없음"; return false; }
        string m = words[0].ToLowerInvariant();
        if (!AIMaintenanceRules.Mode(m)) { error = $"모르는 mode '{words[0]}'(repair|reinforce|upgrade|recover|salvage)"; return false; }
        mode = m;
        for (int i = 1; i < words.Count; i++)
        {
            string w = words[i];
            if (w.StartsWith("where=", StringComparison.Ordinal))
            {
                if (where != null || w.Length == 6) { error = $"'{w}': where는 한 번, 값이 있어야 함"; return false; }
                where = w.Substring(6);
            }
            else if (w.StartsWith("slot=", StringComparison.Ordinal))
            {
                if (slot >= 0 || !int.TryParse(w.Substring(5), out int v) || v < 0) { error = $"'{w}': slot은 한 번, 0 이상의 수"; return false; }
                slot = v;
            }
            else if (w.IndexOf('=') >= 0) { error = $"모르는 인자 '{w}'(slot=N, where=… 만 됨)"; return false; }
            else if (item != null) { error = $"품목은 하나만('{item}', '{w}')"; return false; }
            else item = w;
        }
        return true;
    }

    // "maintcost <slot> [repair|reinforce|upgrade]" (default upgrade): words = the words after maintcost.
    public static bool ParseMaintCost(IList<string> words, out int slot, out string mode)
    {
        slot = -1; mode = "upgrade";
        if (words == null || words.Count < 1 || words.Count > 2 || !int.TryParse(words[0], out int v) || v < 0) return false;
        if (words.Count == 2)
        {
            string m = words[1].ToLowerInvariant();
            if (!AIMaintenanceRules.CostGoal(true, m)) return false;
            mode = m;
        }
        slot = v;
        return true;
    }

    // ------------------------------------------------------------------ 실기 1판 반영 (2026-11-10, 6-실기판정.md D1·D4·D5, 5-재검수.md R1·R3·R6)

    // D1 (/ai tp, /ai arena return, /ai hostto x z): the nearest walkable tile within rad of (x,z), ring by ring (the
    // tile itself first unless skipCenter). found = false: no such tile — the teleport is refused (a body sent into a
    // wall is killed by the game's ResolveStuckPositionSystem).
    public static (int x, int z) NearestWalkable(Func<int, int, bool> walkable, int x, int z, int rad, bool skipCenter, out bool found)
    {
        found = false;
        if (walkable == null) return (x, z);
        for (int d = skipCenter ? 1 : 0; d <= rad; d++)
            for (int dx = -d; dx <= d; dx++)
                for (int dz = -d; dz <= d; dz++)
                    if (Math.Max(Math.Abs(dx), Math.Abs(dz)) == d && walkable(x + dx, z + dz)) { found = true; return (x + dx, z + dz); }
        return (x, z);
    }
    public const int TeleportNear = 3;

    // D4 (/ai chestscan): what the scan did to the chest memory. Found = containers in the radius, Chests = the ones
    // that are chests, New = not remembered at all before, Updated = remembered already and its contents read again,
    // FirstRead = of the Updated ones, those whose contents had never been read (only seen).
    public struct ChestScanTally
    {
        public int Found, Chests, New, Updated, FirstRead;
        public void Container() { Found++; }
        public void Chest(bool remembered, bool contentsKnown)
        {
            Chests++;
            if (!remembered) { New++; return; }
            Updated++;
            if (!contentsKnown) FirstRead++;
        }
        public string LogText => $"containers={Found} chests={Chests} new={New} updated={Updated} firstread={FirstRead}";
        public string ReplyText => $"찾은 {Found}개 중 상자 {Chests}개를 '열어 봄'으로 기억: 새로 기억 {New}개, 이미 기억돼 내용을 갱신 {Updated}개(그중 내용을 처음 읽은 것 {FirstRead}개)";
    }

    // D5 (/ai hand <0~9> [weapon]): the last word makes that slot the chosen weapon too.
    public static bool ParseHand(IList<string> words, out int slot, out bool weapon)
    {
        slot = -1; weapon = false;
        if (words == null || words.Count < 1 || words.Count > 2) return false;
        if (!int.TryParse(words[0], out int v) || v < 0 || v > 9) return false;
        if (words.Count == 2)
        {
            string w = words[1].ToLowerInvariant();
            if (w != "weapon" && w != "무기") return false;
            weapon = true;
        }
        slot = v;
        return true;
    }

    // D5: why the slot cannot be the chosen weapon (null = it can).
    public static string HandWeaponProblem(bool empty, bool isWeapon, bool broken)
    {
        if (empty) return "그 칸이 비어 있음";
        if (!isWeapon) return "그 칸의 물품은 무기가 아님";
        if (broken) return "그 칸의 무기는 부서져 있음";
        return null;
    }

    // R1: a member whose arena return runs (down, coming back up, or on its way to the arena) sends no upper report;
    // the trigger waits and goes after the arrival or the give-up. Only with testcmds.on and arena return on.
    public static bool ReturnHoldsReport(bool testSwitch, bool arenaReturn, bool hpDown, bool down, bool pending)
    {
        return testSwitch && arenaReturn && (hpDown || down || pending);
    }

    // R3: a grave this member had before this down (read while alive) is not this down's grave for the loss record.
    public static bool EarlierGrave(bool testSwitch, bool arenaReturn, ICollection<long> before, long id)
    {
        return testSwitch && arenaReturn && before != null && before.Contains(id);
    }

    // R6: fill remembers what it put where; a slot filled again (it was empty: what the earlier fill put there is gone)
    // replaces its earlier entry instead of being listed twice.
    public static void FillRemember(List<(int slot, int item, int amount)> list, int slot, int item, int amount)
    {
        list.RemoveAll(f => f.slot == slot);
        list.Add((slot, item, amount));
    }
}
