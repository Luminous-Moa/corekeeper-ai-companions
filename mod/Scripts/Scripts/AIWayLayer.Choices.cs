// AIWayLayer.Choices — failure memory for candidate rows.
//   Mark          leave out the rows the failure memory skips; a script's rows are kept.
//   AskNamed      the goal chest's direct errand (the chest the upper model or the host named): asked as named — never left out
//                 (its chest's walk failures read by the chest's cell)
//   SkipSource    query the move rules by tile, otherwise query the specific choice.
//   BlindNear     a blind dig's end failed lately (a blind dig's first failure near it, a walk failed at it)
//   WayLost       the follow goal's way to the host failed for want of a path (its end said no way)
using System;
using System.Collections.Generic;

internal static partial class AIWayLayer
{
    internal static class Choices
    {
        // a candidate as the memory is asked about it: an exit's mouth, else its gate/tile, else a chest errand's chest
        static WayChoiceAsk AskOf(string kind, string key, bool hasTile, int x, int y, bool noSkip, (int x, int y, int dir)[] mouth = null)
        {
            var a = new WayChoiceAsk { Kind = kind, Key = key, NoSkip = noSkip };
            if (mouth != null && mouth.Length > 0) a.Mouth = mouth;
            else if (hasTile && WayNotes.ChoiceSayKey(kind, key, true, x, y).StartsWith("exit:", StringComparison.Ordinal)) a.Mouth = new[] { (x, y, -1) };
            else if (hasTile) { a.HasTile = true; a.X = x; a.Y = y; }
            else if (WayNotes.ErrandChestTile(key, out int cx, out int cy)) { a.HasTile = true; a.X = cx; a.Y = cy; }
            return a;
        }
        static (int x, int y, int dir)[] MouthOf(int[] flat)
        {
            if (flat == null || flat.Length < 3) return null;
            int n = flat.Length / 3;
            var res = new (int x, int y, int dir)[n];
            for (int i = 0; i < n; i++) res[i] = (flat[i * 3], flat[i * 3 + 1], flat[i * 3 + 2]);
            return res;
        }
        // a left-out candidate's line (where, what blocked, what lets it go — WayNotes.LeftOut), named by the key it was
        // asked by (WayNotes.ChoiceSayKey: an exploration through an exit is that exit); a key with no cell uses AIChoiceHead.Short
        static string Line(AsmCand c, WayVerdict v)
        {
            string at = WayNotes.ChoiceSayKey(c.kind, c.key, c.hasTile, c.tx, c.ty);
            string head = AIChoiceHead.HasCellKey(at) ? null : AIChoiceHead.Short(c.kind, at, c.mode, c.item, c.label, c.hasTile, c.tx, c.ty);
            return WayNotes.LeftOut(at, v.Rec, v.ReleaseIn, head);
        }
        static string CandLine(AICandidate c, WayVerdict v)
        {
            string at = WayNotes.ChoiceSayKey(c.kind, c.key, c.hasTile, c.tile.x, c.tile.y);
            string head = AIChoiceHead.HasCellKey(at) ? null : AIChoiceHead.Short(c.kind, at, c.actionMode ?? "", "", c.targetLabel ?? "", c.hasTile, c.tile.x, c.tile.y);
            return WayNotes.LeftOut(at, v.Rec, v.ReleaseIn, head);
        }
        static bool EvalChoice(
            AIWayMemory mem, IWayNow me,
            string kind, string key, bool hasTile, int tx, int ty, bool noSkip, (int x, int y, int dir)[] mouth,
            out WayChooser chooser, out WayVerdict v)
        {
            chooser = WayChooser.Code;
            v = default;
            var ck = AIWayMemory.ChoiceKindOf(kind, key);
            if (ck == WayChoiceKind.Skip || string.IsNullOrEmpty(key)) return false;
            bool factOnly = ck == WayChoiceKind.FactOnly || noSkip;
            chooser = factOnly ? WayChooser.Named : WayChooser.Code;
            v = mem.AskChoice(chooser, AskOf(kind, key, hasTile, tx, ty, factOnly, mouth), me);
            return v.Kind != WayVerdictKind.Use;
        }
        // Shared failure filtering for Mark and MarkAdded.
        static bool ApplyChoice(
            AIWayMemory mem, IWayNow me, bool decides,
            string kind, string key, bool hasTile, int tx, int ty, bool noSkip, (int x, int y, int dir)[] mouth,
            Func<WayVerdict, string> makeLine,
            List<string> skipped, List<string> keys)
        {
            if (!EvalChoice(mem, me, kind, key, hasTile, tx, ty, noSkip, mouth, out _, out var v)) return false;
            if (v.Skip && !decides)
            {
                skipped.Add(makeLine(v));
                keys?.Add(key);
                return true;
            }
            return false;
        }

        // keys: the left-out lines' keys, in their order
        internal static List<string> Mark(List<AsmCand> list, bool decides, out List<string> keys)
        {
            var skipped = new List<string>(); keys = new List<string>();
            var mem = Memory.Of();
            if (mem != null)
            {
                var me = Memory.NowHere();
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    var c = list[i];
                    if (ApplyChoice(mem, me, decides, c.kind, c.key, c.hasTile, c.tx, c.ty, c.noSkip, null,
                        v => Line(c, v), skipped, keys))
                        list.RemoveAt(i);
                }
            }
            return skipped;
        }

        // Only candidates appended by travel need a second pass.
        internal static List<string> MarkAdded(List<AICandidate> list, int fromIndex, bool decides)
        {
            var skipped = new List<string>();
            if (list == null || fromIndex < 0 || fromIndex >= list.Count) return skipped;
            var mem = Memory.Of();
            if (mem != null)
            {
                var me = Memory.NowHere();
                for (int i = list.Count - 1; i >= fromIndex; i--)
                {
                    var c = list[i];
                    if (ApplyChoice(mem, me, decides, c.kind, c.key, c.hasTile, c.tile.x, c.tile.y, false, MouthOf(c.exploreMouth),
                        v => CandLine(c, v), skipped, null))
                        list.RemoveAt(i);
                }
            }
            return skipped;
        }

        // The ask lets go of the records whose release condition is met, as every ask of the memory does.
        internal static WayVerdict AskNamed(string kind, string key)
        {
            var mem = Memory.Of(); if (mem == null) return new WayVerdict { Kind = WayVerdictKind.Use };
            return mem.AskChoice(WayChooser.Named, AskOf(kind, key, false, 0, 0, false), Memory.NowHere());
        }

        internal static bool SkipSource(string key, int x, int y, bool rulesPick)
        {
            if (rulesPick) return Memory.SkipTile(x, y, false);
            var mem = Memory.Of(); if (mem == null) return false;
            return mem.AskChoice(WayChooser.Code, AskOf("dig", key, true, x, y, false), Memory.NowHere()).Skip;
        }

        internal static bool BlindNear(int x, int y)
        {
            var mem = Memory.Of(); if (mem == null) return false;
            return mem.Find(WayPlace.Tile(x, y, 0f, true), Memory.NowHere(), new WayAskFor { Reasons = w => w == WayReason.BlindDigNear || w == WayReason.Failed }) != null;
        }

        internal static bool WayLost(string key)
        {
            var mem = Memory.Of(); if (mem == null) return false;
            return mem.LastByKey(key, r => r.Ev.NoWayEnd, Memory.NowHere()) != null;
        }
    }
}
