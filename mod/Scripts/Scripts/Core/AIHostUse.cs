// AIHostUse — 호스트 쓰는 중 (사용자 결정 2026-11-17: "물건 옮기기와 넓히기 7번 호스트가 3칸 이내라고 멈추거나 하지 마. 쓰는 중이 아니면 그냥
// 행동해." · "사용여부 확인 관련은 나 안으로" · "1. 나 / 2. 가"): whether the host (the person playing on this machine) is using a placed object —
// the one rule for every caller (the base design's moves now; 넓히기 7 may ask the same). Unity-free: core-tests BASEPLANMOVE HostUse.
//   Using   a chest window (Manager.ui.isChestInventoryUIShowing) or a station window (a crafting window of a building — not the host's own
//           inventory crafting —, a salvage or upgrade forge window: review-hostuse 꼭1) open, and that window's object on a tile of the
//           footprint (x0, y0, w × h; any tile: 결정 2 가). Of builds the sight from the window flags. A window open
//           whose object could not be read: using (결정 1 나 — wait rather than strike). Windows closed: not using, whatever handler is left
//           (the game keeps activeCraftingHandler after a window closes). The host standing near: nothing.
//   The game fills HostUseSight (AIBaseTidyRun.HostUse): the window flags and the tile of each window's object, read from the host's client
//   world (the object's LocalTransform position → tile, as the server's entity position gives the placed tile — m0 F) [실기 확인].

/// <summary>What the host's game shows now: a chest window / a crafting window of a building open, and each window's object tile when read.</summary>
public sealed class HostUseSight
{
    public bool ChestUi, CraftUi;          // the window is showing
    public bool ChestKnown, CraftKnown;    // its object's tile was read (false with the window open: not known → using)
    public int ChestX, ChestY, CraftX, CraftY;
}

public static class AIHostUse
{
    /// <summary>The host uses the object whose footprint is (x0, y0) w × h: a window showing on one of its tiles, or one showing whose object is
    /// not known.</summary>
    public static bool Using(HostUseSight s, int x0, int y0, int w, int h)
    {
        if (s == null) return false;
        return s.ChestUi && (!s.ChestKnown || In(s.ChestX, s.ChestY, x0, y0, w, h)) || s.CraftUi && (!s.CraftKnown || In(s.CraftX, s.CraftY, x0, y0, w, h));
    }

    /// <summary>review-hostuse 꼭1 · 확인1 · 2: the sight from the host's windows — a chest window (its object tile when read); a station window: a
    /// crafting window of a building, or a salvage / upgrade forge window (always a station's), its tile from the crafting handler. A crafting
    /// window whose handler is the host's own inventory crafting is no station; a station window with no handler, or its tile not read: not
    /// known (using, 결정 1).</summary>
    public static HostUseSight Of(bool chestUi, bool chestRead, int cx, int cy, bool craftUi, bool salvageUi, bool forgeUi, bool handlerNull, bool handlerOwn, bool craftRead, int kx, int ky)
    {
        var s = new HostUseSight { ChestUi = chestUi, ChestKnown = chestUi && chestRead, ChestX = cx, ChestY = cy };
        bool ownOnly = craftUi && !salvageUi && !forgeUi && !handlerNull && handlerOwn;   // the inventory's own crafting: no station
        s.CraftUi = (craftUi || salvageUi || forgeUi) && !ownOnly;
        s.CraftKnown = s.CraftUi && !handlerNull && !handlerOwn && craftRead;
        s.CraftX = kx; s.CraftY = ky;
        return s;
    }

    /// <summary>기지 넓히기 1차 X5 (plan-6 3.10 A8): the one clock of a wait on the host using a thing — 30 min after since the wait ends (the
    /// thing is used anyway: a chest put in — X0-7 it takes it with its window open on the host's screen; a move claimed). since 0: none yet.</summary>
    public const long UseWaitSeconds = 30 * 60;
    public static bool UseWait(long since, long unix) => since > 0 && unix - since >= UseWaitSeconds;

    static bool In(int x, int y, int x0, int y0, int w, int h) => x >= x0 && y >= y0 && x < x0 + System.Math.Max(1, w) && y < y0 + System.Math.Max(1, h);
}
