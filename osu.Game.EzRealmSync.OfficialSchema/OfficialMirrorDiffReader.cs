using osu.Game.EzRealmSync.Contracts;
using osu.Game.EzRealmSync.OfficialSchema.V51;
using Realms;
using RealmInstance = Realms.Realm;

namespace osu.Game.EzRealmSync.OfficialSchema
{
    /// <summary>官方镜像只读 → Diff 实体 DTO。</summary>
    public static class OfficialMirrorDiffReader
    {
        public static RealmReadResult Read(RealmReadJob job)
        {
            try
            {
                using var realm = OfficialMirrorRealm.OpenPinned(job.RealmFilePath, job.PinnedDiskSchemaVersion, readOnly: true);
                var kinds = parseEntityKinds(job.EntityKinds);
                var entities = enumerate(realm).Where(e => kinds.Count == 0 || kinds.Contains(e.EntityKind)).ToList();

                return new RealmReadResult
                {
                    Success = true,
                    Entities = entities,
                };
            }
            catch (Exception ex)
            {
                return new RealmReadResult
                {
                    Success = false,
                    ErrorMessage = ex.Message,
                };
            }
        }

        private static IEnumerable<RealmDiffEntityDto> enumerate(RealmInstance realm)
        {
            foreach (var set in realm.DynamicApi.All("BeatmapSet").AsEnumerable().Where(s => !get<bool>(s, "DeletePending")))
            {
                var firstBeatmap = set.DynamicApi.GetList<IRealmObjectBase>("Beatmaps").FirstOrDefault();
                IRealmObjectBase? metadata = firstBeatmap == null ? null : get<IRealmObjectBase>(firstBeatmap, "Metadata");
                yield return new RealmDiffEntityDto
                {
                    Id = get<Guid>(set, "ID"),
                    EntityKind = "BeatmapSet",
                    Hash = get<string>(set, "Hash") ?? string.Empty,
                    Title = metadata == null ? string.Empty : get<string>(metadata, "Title") ?? string.Empty,
                    Artist = metadata == null ? string.Empty : get<string>(metadata, "Artist") ?? string.Empty,
                    OnlineId = get<int>(set, "OnlineID"),
                };
            }

            foreach (var beatmap in realm.DynamicApi.All("Beatmap").AsEnumerable())
            {
                IRealmObjectBase? set = get<IRealmObjectBase>(beatmap, "BeatmapSet");
                if (get<bool>(beatmap, "Hidden") || set == null || get<bool>(set, "DeletePending"))
                    continue;

                IRealmObjectBase? metadata = get<IRealmObjectBase>(beatmap, "Metadata");
                IRealmObjectBase? ruleset = get<IRealmObjectBase>(beatmap, "Ruleset");

                yield return new RealmDiffEntityDto
                {
                    Id = get<Guid>(beatmap, "ID"),
                    EntityKind = "Beatmap",
                    Hash = get<string>(beatmap, "Hash") ?? string.Empty,
                    Title = metadata == null ? string.Empty : get<string>(metadata, "Title") ?? string.Empty,
                    Artist = metadata == null ? string.Empty : get<string>(metadata, "Artist") ?? string.Empty,
                    Ruleset = ruleset == null ? string.Empty : get<string>(ruleset, "ShortName") ?? string.Empty,
                    DifficultyName = get<string>(beatmap, "DifficultyName"),
                };
            }

            foreach (var score in realm.All<ScoreInfo>().AsEnumerable().Where(s => !s.DeletePending))
            {
                IRealmObjectBase? beatmap = get<IRealmObjectBase>(score, "BeatmapInfo");
                IRealmObjectBase? metadata = beatmap == null ? null : get<IRealmObjectBase>(beatmap, "Metadata");

                yield return new RealmDiffEntityDto
                {
                    Id = score.ID,
                    EntityKind = "Score",
                    Hash = score.Hash,
                    Title = metadata == null ? score.BeatmapHash : get<string>(metadata, "Title") ?? score.BeatmapHash,
                    Artist = metadata == null ? string.Empty : get<string>(metadata, "Artist") ?? string.Empty,
                    Ruleset = score.Ruleset.ShortName,
                    Date = score.Date,
                };
            }

            foreach (var collection in realm.All<BeatmapCollection>().AsEnumerable())
            {
                yield return new RealmDiffEntityDto
                {
                    Id = collection.ID,
                    EntityKind = "BeatmapCollection",
                    Title = collection.Name,
                    CollectionBeatmapCount = collection.BeatmapMD5Hashes.Count,
                    CollectionHashFingerprint = fingerprintHashes(collection.BeatmapMD5Hashes),
                };
            }
        }

        private static string fingerprintHashes(IList<string> hashes)
        {
            if (hashes.Count == 0)
                return string.Empty;

            string[] sorted = hashes.OrderBy(h => h, StringComparer.Ordinal).ToArray();
            return string.Join("|", sorted);
        }

        private static HashSet<string> parseEntityKinds(IReadOnlyList<string> kinds)
        {
            if (kinds.Count == 0)
                return new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            return kinds.Where(k => !string.IsNullOrWhiteSpace(k)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        private static T? get<T>(IRealmObjectBase obj, string property)
        {
            try
            {
                return obj.DynamicApi.Get<T>(property);
            }
            catch
            {
                return default;
            }
        }
    }
}
