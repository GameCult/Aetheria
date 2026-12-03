using System.Linq;
using GameCult.Caching;

// Tooling for fixtures that mint a processing unit by hand: a unit installed by a test runs nothing until it is tooled
// (ruling facilities-tooled-retooling-is-investment), as one a generated run is tooled by Tooling.Deal.
internal static class TestTooling
{
    // Tools the unit for the recipe of its design's book that makes `good`, or the book's first recipe when none is named. A raw design
    // (a rig) is not tooled, and neither is a design with an empty book.
    public static EquippableItem Tool(CultCache cache, EquippableItem unit, string good = null)
    {
        var book = Production.RunList(cache, unit.Data.Key);
        if (book.Count == 0 || Tooling.IsRawDesign(cache, unit.Data.Key)) return unit;
        var recipe = good == null ? book[0] : book.First(candidate => candidate.Output.Key.Equals(new CultRecordKey(good)));
        Tooling.Tool(cache, unit, recipe);
        return unit;
    }
}
