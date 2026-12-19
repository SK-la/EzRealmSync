using osu.Game.EzRealmSync.Models;

namespace osu.Game.EzRealmSync.Realm
{
    /// <summary>
    /// 双库 Diff：优先按 GUID 匹配，GUID 不一致时按同类型的内容 Hash 进行唯一匹配。
    /// </summary>
    public static class RealmDiffEngine
    {
        public static ScanResult Compare(
            RealmDiffSnapshot source,
            RealmDiffSnapshot target,
            IReadOnlyList<EntityKind> entityKinds,
            IProgress<ScanProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            var sourceRows = source.EnumerateKinds(entityKinds).ToList();
            var targetRows = target.EnumerateKinds(entityKinds).ToList();

            var sourceById = sourceRows.ToDictionary(e => (e.EntityKind, e.Id));
            var targetById = targetRows.ToDictionary(e => (e.EntityKind, e.Id));

            // GUID 在不同 Realm 副本之间可能被重建。Hash 是文件/内容身份，适合作为
            // GUID 失败后的备用键。只接受两侧都唯一的 Hash，避免重复或空 Hash 被误配对。
            var matchedSourceIds = new HashSet<(EntityKind, Guid)>();
            var matchedTargetIds = new HashSet<(EntityKind, Guid)>();
            var pairs = new List<(RealmDiffEntity Source, RealmDiffEntity Target)>();

            foreach (var (key, sourceEntity) in sourceById)
            {
                if (targetById.TryGetValue(key, out var targetEntity))
                {
                    matchedSourceIds.Add(key);
                    matchedTargetIds.Add(key);
                    pairs.Add((sourceEntity, targetEntity));
                }
            }

            var sourceHashGroups = sourceRows
                .Where(e => !matchedSourceIds.Contains((e.EntityKind, e.Id)) && !string.IsNullOrWhiteSpace(e.Hash))
                .GroupBy(e => (e.EntityKind, Hash: normalizeHash(e.Hash)))
                .ToDictionary(g => g.Key, g => g.ToList());
            var targetHashGroups = targetRows
                .Where(e => !matchedTargetIds.Contains((e.EntityKind, e.Id)) && !string.IsNullOrWhiteSpace(e.Hash))
                .GroupBy(e => (e.EntityKind, Hash: normalizeHash(e.Hash)))
                .ToDictionary(g => g.Key, g => g.ToList());

            foreach (var (key, sourceGroup) in sourceHashGroups)
            {
                if (sourceGroup.Count != 1 || !targetHashGroups.TryGetValue(key, out var targetGroup) || targetGroup.Count != 1)
                    continue;

                var sourceEntity = sourceGroup[0];
                var targetEntity = targetGroup[0];
                matchedSourceIds.Add((sourceEntity.EntityKind, sourceEntity.Id));
                matchedTargetIds.Add((targetEntity.EntityKind, targetEntity.Id));
                pairs.Add((sourceEntity, targetEntity));
            }

            var sourceOnly = new List<DiffItem>();
            var targetOnly = new List<DiffItem>();
            var conflicted = new List<DiffItem>();

            int total = sourceById.Count + targetById.Count;
            int processed = 0;

            void report(string message)
            {
                if (total == 0)
                {
                    progress?.Report(new ScanProgress { Progress = 1, Message = message });
                    return;
                }

                progress?.Report(new ScanProgress
                {
                    Progress = Math.Clamp(processed / (double)total, 0, 1),
                    Message = message,
                });
            }

            report("正在比对仅源有 / 不一致…");

            foreach (var (key, sourceEntity) in sourceById)
            {
                cancellationToken.ThrowIfCancellationRequested();
                processed++;

                if (!matchedSourceIds.Contains(key))
                {
                    sourceOnly.Add(toDiffItem(sourceEntity, DiffCategory.SourceOnly));
                }
            }

            foreach (var (sourceEntity, targetEntity) in pairs)
            {
                string? summary = RealmDiffConflictRules.GetConflictSummary(sourceEntity, targetEntity);
                if (summary != null)
                    conflicted.Add(toDiffItem(targetEntity, DiffCategory.Conflicted, summary));
            }

            report("正在比对仅目标有…");

            foreach (var (key, targetEntity) in targetById)
            {
                cancellationToken.ThrowIfCancellationRequested();
                processed++;

                if (!matchedTargetIds.Contains(key))
                    targetOnly.Add(toDiffItem(targetEntity, DiffCategory.TargetOnly));
            }

            progress?.Report(new ScanProgress { Progress = 1, Message = "扫描完成" });

            return new ScanResult
            {
                SourceOnly = sourceOnly,
                TargetOnly = targetOnly,
                Conflicted = conflicted,
            };
        }

        private static string normalizeHash(string hash) => hash.Trim().ToUpperInvariant();

        private static DiffItem toDiffItem(RealmDiffEntity entity, DiffCategory category, string? conflictSummary = null) => new DiffItem
        {
            Id = entity.Id,
            Category = category,
            EntityKind = entity.EntityKind,
            Title = entity.Title,
            Artist = entity.Artist,
            Hash = entity.Hash,
            Ruleset = entity.Ruleset,
            Date = entity.Date,
            ConflictSummary = conflictSummary,
        };
    }
}
