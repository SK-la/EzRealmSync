using osu.Game.EzRealmSync.Models;

namespace osu.Game.EzRealmSync.Realm
{
    /// <summary>
    /// 在 <see cref="RealmDiffEngine"/> 的 GUID Diff 结果上应用集合运算筛选。
    /// </summary>
    public static class RealmSetCompareHelper
    {
        public static ScanResult ApplyOperation(ScanResult diff, RealmSetOperation operation) => operation switch
        {
            RealmSetOperation.Intersection => new ScanResult { Conflicted = diff.Conflicted },
            RealmSetOperation.Union => new ScanResult
            {
                SourceOnly = diff.SourceOnly,
                TargetOnly = diff.TargetOnly,
                Conflicted = diff.Conflicted,
            },
            RealmSetOperation.SymmetricDifference => new ScanResult
            {
                SourceOnly = diff.SourceOnly,
                TargetOnly = diff.TargetOnly,
            },
            _ => diff,
        };

        public static IReadOnlyList<EntityKind> ToEntityKinds(EntityKindFilter filter) => filter switch
        {
            // A beatmap set hash summarizes its children. Comparing it separately makes a
            // removed difficulty look like an entirely different set even when the remaining
            // difficulties still have matching content hashes. Treat the legacy set filter as
            // a difficulty comparison and never include BeatmapSet rows in sync diffs.
            EntityKindFilter.BeatmapSet => new[] { EntityKind.Beatmap },
            EntityKindFilter.Beatmap => new[] { EntityKind.Beatmap },
            EntityKindFilter.Score => new[] { EntityKind.Score },
            EntityKindFilter.BeatmapCollection => new[] { EntityKind.BeatmapCollection },
            EntityKindFilter.Skin => new[] { EntityKind.Skin },
            _ => new[] { EntityKind.Beatmap, EntityKind.BeatmapCollection, EntityKind.Skin },
        };
    }
}
