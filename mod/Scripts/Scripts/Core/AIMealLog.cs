// AIMealLog — the shape of the "eat" memory event (먹은음식-기억, 2026-11-12). Unity-free (Tools/core-tests).
// Live play 2026-11-12: eating was never written to the experience record (events.jsonl had no eat at all; the four
// characters ate 28 times in about 50 minutes), so a question about food could only be answered from the bag.
//
// One event per eat, written the moment the count went down (AIExperience.Ate; HEAD decision after review 1). The first
// version wrote one event per meal when the meal closed: the eat was missing from recall for 30 s–2 min, a meal still
// open was lost on a hard quit, and the event stood after what was written in the meantime. The amount is small (28 eats
// in 50 minutes for four characters), so the eats are written as they happen and the memory graph (memgraph.mjs
// mealsOf) shows eats that follow each other within 30 s (at most 120 s from the first) as one meal.
//
// ents: item:<ObjectID name> only (no cell / area key, as item_first; 기억 정비 R4). d: item, n (count eaten: 1, or what
// one inventory "use" took), add (hunger one gives, game data; 0 none), hunger (read as the count went down: the game
// may add this eat's hunger in the same or the next tick; -1 not known), var (only for a variation: cooked dishes),
// tile [x,y] (only when known), with (the people near; only when they were looked at).
using System.Collections.Generic;
using System.Text;

public static class AIMealLog
{
    public static List<string> Ents(string item) => string.IsNullOrEmpty(item) ? new List<string>() : new List<string> { "item:" + item };

    public static string Json(string item, int variation, int n, int add, int hunger, int[] tile, IList<string> with = null)
    {
        var sb = new StringBuilder("{\"item\":").Append(ExpJson.S(item ?? "")).Append(",\"n\":").Append(n).Append(",\"add\":").Append(add).Append(",\"hunger\":").Append(hunger);
        if (variation != 0) sb.Append(",\"var\":").Append(variation);
        if (tile != null && tile.Length == 2) sb.Append(",\"tile\":[").Append(tile[0]).Append(',').Append(tile[1]).Append(']');
        return sb.Append(ExpMoment.WithJson(with)).Append('}').ToString();
    }
}
