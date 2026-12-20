using osu.Game.EzRealmSync.Contracts;
using osu.Game.EzRealmSync.IO;
using osu.Game.EzRealmSync.Models;
using osu.Game.EzRealmSync.Realm.Dynamic;
using Realms;

namespace osu.Game.EzRealmSync.Realm
{
    /// <summary>
    /// 将官方基线 DTO upsert 进目标库：只写白名单列，不改 schema，不碰 Ez 列。
    /// </summary>
    public static class DynamicBaselineWriter
    {
        public static ApplyResult Apply(
            ApplyRequest request,
            RealmSyncApplyBundle bundle,
            string targetRealmPath,
            IProgress<ApplyProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            using var session = DynamicRealmSession.OpenDynamic(targetRealmPath, readOnly: false);
            var idSet = request.ItemIds.ToHashSet();
            var skips = new SkipCollector();
            int applied = 0;

            // 写前的目标库 schema：既落盘一份快照，也作为"只填单元格"的比对基准。
            RealmSchemaSnapshotStore.Default.TryCapture(session);
            RealmSchemaSnapshot schemaBefore = DynamicSchemaReader.Read(session);

            // 官方目标（磁盘版本 < 1000）要按官方能还原的口径过滤：Ez 规则集 / 外部托管的谱面集、
            // 以及 Ez 判定语义或非官方 mod 的成绩写过去只会变成官方端看不见或语义错误的行。
            bool officialTarget = RealmSchemaSafety.IsOfficialDiskSchema(session.DiskSchemaVersion);

            // Ez 扩展列 = 目标独有、官方没有的列；覆盖写入（删行重建）必须把它们原值搬回去。
            EzColumnResolver ezColumns = EzColumnResolver.Resolve(session);

            // 故意用显式事务而非 Realm.Write(闭包)：Write 是同步执行、闭包内的 session 不会被提前释放，
            // 但「闭包捕获外层 using 变量」会让 IDE 逐处报 AccessToDisposedClosure，噪声压过收益。
            using (var transaction = session.Realm.BeginWrite())
            {
                foreach (var set in bundle.BeatmapSets.Where(s => idSet.Contains(s.ID)))
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (officialTarget && !shouldExportSet(set, skips))
                        continue;

                    upsertBeatmapSet(session, ezColumns, set);
                    applied++;
                }

                foreach (var beatmap in bundle.Beatmaps.Where(b => idSet.Contains(b.ID)))
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (officialTarget && !OfficialExportPolicy.IsOfficialRuleset(beatmap.RulesetShortName, null))
                    {
                        skips.Add($"规则集 {beatmap.RulesetShortName} 是 Ez 专用的，官方客户端打不开这条难度：难度 {beatmap.DifficultyName}");
                        continue;
                    }

                    if (upsertStandaloneBeatmap(session, beatmap))
                        applied++;
                }

                foreach (var collection in bundle.Collections.Where(c => idSet.Contains(c.ID)))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    upsertCollection(session, ezColumns, collection);
                    applied++;
                }

                foreach (var skin in bundle.Skins.Where(s => idSet.Contains(s.ID)))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (upsertSkin(session, ezColumns, skin))
                        applied++;
                }

                // 成绩链接靠 BeatmapHash；索引建在这里，才能带上本次刚写入的难度。
                Dictionary<string, IRealmObjectBase>? beatmapsByHash = null;

                foreach (var score in bundle.Scores.Where(s => idSet.Contains(s.ID)))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    beatmapsByHash ??= buildBeatmapHashIndex(session);

                    if (officialTarget && !isOfficialScore(score, skips))
                        continue;

                    if (upsertScore(session, ezColumns, score, beatmapsByHash, skips))
                        applied++;
                }

                RealmSchemaDriftGuard.EnsureUnchanged(schemaBefore, DynamicSchemaReader.Read(session.Realm), targetRealmPath);
                transaction.Commit();
            }

            if (applied > 0)
                RealmFileWriteStamp.MarkWritten(targetRealmPath);

            progress?.Report(new ApplyProgress
            {
                Progress = 1,
                Message = skips.Count == 0 ? "写入完成" : $"写入完成，跳过 {skips.Count} 项。",
            });
            return new ApplyResult
            {
                AppliedCount = applied,
                SkippedCount = skips.Count,
                SkipReasons = skips.Reasons,
            };
        }

        public static ApplyResult SoftDelete(
            ApplyRequest request,
            string realmFilePath,
            IProgress<ApplyProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            using var session = DynamicRealmSession.OpenDynamic(realmFilePath, readOnly: false);
            int applied = 0;

            RealmSchemaSnapshotStore.Default.TryCapture(session);
            RealmSchemaSnapshot schemaBefore = DynamicSchemaReader.Read(session);

            using (var transaction = session.Realm.BeginWrite())
            {
                foreach (Guid id in request.ItemIds)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (trySetDeletePending(session, OfficialBaselineSchema.BeatmapSet, id)
                        || trySetDeletePending(session, OfficialBaselineSchema.Skin, id)
                        || trySetDeletePending(session, OfficialBaselineSchema.Score, id))
                    {
                        applied++;
                        continue;
                    }

                    if (session.HasClass(OfficialBaselineSchema.BeatmapCollection)
                        && DynamicRealmAccess.Find(session.Realm, OfficialBaselineSchema.BeatmapCollection, id) is { } collection)
                    {
                        session.Realm.Remove(collection);
                        applied++;
                    }
                }

                RealmSchemaDriftGuard.EnsureUnchanged(schemaBefore, DynamicSchemaReader.Read(session.Realm), realmFilePath);
                transaction.Commit();
            }

            if (applied > 0)
                RealmFileWriteStamp.MarkWritten(realmFilePath);

            progress?.Report(new ApplyProgress { Progress = 1, Message = "删除完成" });
            return new ApplyResult { AppliedCount = applied };
        }

        private static bool trySetDeletePending(DynamicRealmSession session, string className, Guid id)
        {
            if (!session.HasClass(className))
                return false;

            if (DynamicRealmAccess.Find(session.Realm, className, id) is not { } obj)
                return false;

            DynamicRealmAccess.Set(obj, className, "DeletePending", true);
            return true;
        }

        private static void upsertBeatmapSet(DynamicRealmSession session, EzColumnResolver ezColumns, OfficialBeatmapSetDto dto)
        {
            if (!session.HasClass(OfficialBaselineSchema.BeatmapSet))
                return;

            var existing = DynamicRealmAccess.Find(session.Realm, OfficialBaselineSchema.BeatmapSet, dto.ID);
            var setEzValues = captureEzOnlyValues(ezColumns, OfficialBaselineSchema.BeatmapSet, existing);
            if (existing != null)
                session.Realm.Remove(existing);

            var set = DynamicRealmAccess.Create(session.Realm, OfficialBaselineSchema.BeatmapSet, dto.ID);
            DynamicRealmAccess.Set(set, OfficialBaselineSchema.BeatmapSet, "OnlineID", dto.OnlineID);
            DynamicRealmAccess.Set(set, OfficialBaselineSchema.BeatmapSet, "DateAdded", dto.DateAdded);
            DynamicRealmAccess.Set(set, OfficialBaselineSchema.BeatmapSet, "DateSubmitted", dto.DateSubmitted);
            DynamicRealmAccess.Set(set, OfficialBaselineSchema.BeatmapSet, "DateRanked", dto.DateRanked);
            DynamicRealmAccess.Set(set, OfficialBaselineSchema.BeatmapSet, "Status", dto.StatusInt);
            DynamicRealmAccess.Set(set, OfficialBaselineSchema.BeatmapSet, "DeletePending", false);
            DynamicRealmAccess.Set(set, OfficialBaselineSchema.BeatmapSet, "Hash", dto.Hash);
            DynamicRealmAccess.Set(set, OfficialBaselineSchema.BeatmapSet, "Protected", dto.Protected);
            DynamicRealmAccess.Set(set, OfficialBaselineSchema.BeatmapSet, "OnlineOffset", dto.OnlineOffset);
            restoreEzOnlyValues(ezColumns, OfficialBaselineSchema.BeatmapSet, set, setEzValues);

            linkFiles(session, set, dto.Files);

            foreach (var beatmapDto in dto.Beatmaps)
            {
                if (beatmapDto.Hidden)
                    continue;

                var existingBeatmap = DynamicRealmAccess.Find(session.Realm, OfficialBaselineSchema.Beatmap, beatmapDto.ID);
                var beatmapEzValues = captureEzOnlyValues(ezColumns, OfficialBaselineSchema.Beatmap, existingBeatmap);
                if (existingBeatmap != null)
                    session.Realm.Remove(existingBeatmap);

                var beatmap = createBeatmap(session, beatmapDto);
                restoreEzOnlyValues(ezColumns, OfficialBaselineSchema.Beatmap, beatmap, beatmapEzValues);
                linkBeatmapToSet(session, beatmap, set);
            }
        }

        /// <summary>
        /// 暂存一行的 Ez 扩展列原值。目标 schema 里没有这些列（官方库）时自然取不到，返回空。
        /// </summary>
        private static Dictionary<string, RealmValue>? captureEzOnlyValues(
            EzColumnResolver ezColumns,
            string className,
            IRealmObjectBase? existing)
        {
            if (existing == null)
                return null;

            Dictionary<string, RealmValue>? captured = null;

            foreach (string property in ezColumns.EzColumnsOf(className))
            {
                if (DynamicRealmAccess.GetRaw(existing, property) is not { } value)
                    continue;

                (captured ??= new Dictionary<string, RealmValue>(StringComparer.Ordinal))[property] = value;
            }

            return captured;
        }

        /// <summary>
        /// 删行重建后把 Ez 列原值写回。写的是**同一行删除前的原值**，与「同步只写白名单列」不冲突；
        /// 不还原会让覆盖同步静默清空 Ez 列（ExternalContentRoot、XxyStarRating、Score.Passed 等）。
        /// </summary>
        private static void restoreEzOnlyValues(
            EzColumnResolver ezColumns,
            string className,
            IRealmObjectBase target,
            Dictionary<string, RealmValue>? captured)
        {
            if (captured == null)
                return;

            foreach ((string property, RealmValue value) in captured)
            {
                if (!ezColumns.IsEzColumn(className, property))
                    continue;

                DynamicRealmAccess.SetRaw(target, property, value);
            }
        }

        /// <summary>
        /// 单独同步难度：目标已有父谱面集时补齐/更新该难度；父集合缺失则报错（与 typed 路径同语义），
        /// 不做「写了个没人引用的孤儿难度」。
        /// </summary>
        private static bool upsertStandaloneBeatmap(DynamicRealmSession session, OfficialBeatmapDto dto)
        {
            if (!session.HasClass(OfficialBaselineSchema.Beatmap))
                return false;

            var existing = DynamicRealmAccess.Find(session.Realm, OfficialBaselineSchema.Beatmap, dto.ID);
            if (existing != null)
            {
                writeBeatmapFields(session, existing, dto);

                if (dto.BeatmapSetID != Guid.Empty
                    && DynamicRealmAccess.Find(session.Realm, OfficialBaselineSchema.BeatmapSet, dto.BeatmapSetID) is { } targetParent)
                {
                    linkBeatmapToSet(session, existing, targetParent);
                }

                return true;
            }

            if (dto.BeatmapSetID == Guid.Empty
                || DynamicRealmAccess.Find(session.Realm, OfficialBaselineSchema.BeatmapSet, dto.BeatmapSetID) is not { } parent)
            {
                throw new InvalidOperationException(
                    $"目标库中不存在难度 {dto.ID} 所属的谱面集，请先同步谱面集（或改为选择整个谱面集）。");
            }

            var created = createBeatmap(session, dto);
            linkBeatmapToSet(session, created, parent);
            return true;
        }

        /// <summary>
        /// 官方目标下这个谱面集能不能写：外部托管的集（内容在 Ez 的外部目录，官方只认 <c>files/</c>）
        /// 与只含 Ez 规则集难度的集写过去等于「官方看不见内容 / 打开就一个空集」，直接跳过并记录原因。
        /// </summary>
        private static bool shouldExportSet(OfficialBeatmapSetDto set, SkipCollector skips)
        {
            if (set.ExternallyHosted)
            {
                skips.Add($"谱面集 {set.Hash} 的内容位于 Ez 外部目录，官方客户端读不到，未写入");
                return false;
            }

            var beatmaps = set.Beatmaps.Where(b => !b.Hidden).ToList();

            if (beatmaps.Count == 0)
                return true;

            if (beatmaps.Any(b => OfficialExportPolicy.IsOfficialRuleset(b.RulesetShortName, null)))
                return true;

            skips.Add($"谱面集 {set.Hash} 只含 Ez 专用规则集难度，官方客户端打不开，未写入");
            return false;
        }

        /// <summary>官方目标下这条成绩能不能写：官方规则集 + 双 Lazer 判定/血条语义 + mod 全在官方名录里。</summary>
        private static bool isOfficialScore(OfficialScoreDto score, SkipCollector skips)
        {
            if (!OfficialExportPolicy.IsOfficialRuleset(score.RulesetShortName, null))
            {
                skips.Add($"成绩的规则集 {score.RulesetShortName} 是 Ez 专用的，官方客户端无法还原，未写入");
                return false;
            }

            if (score.ManiaHitMode > 0 || score.ManiaHealthMode > 0)
            {
                skips.Add("成绩使用 Ez 判定语义（非 Lazer 判定/血条），官方重算会算错，未写入");
                return false;
            }

            if (!OfficialExportPolicy.areModsOfficial(score.RulesetShortName, score.ModsJson))
            {
                skips.Add("成绩带有官方客户端不认识的 mod，官方无法还原，未写入");
                return false;
            }

            return true;
        }

        private static void linkBeatmapToSet(DynamicRealmSession session, IRealmObjectBase beatmap, IRealmObjectBase set)
        {
            DynamicRealmAccess.Set(beatmap, OfficialBaselineSchema.Beatmap, "BeatmapSet", set);

            object? list = DynamicRealmAccess.GetListRaw(set, "Beatmaps");
            if (list == null)
                return;

            Guid id = DynamicRealmAccess.Get<Guid>(beatmap, "ID");
            if (DynamicRealmAccess.EnumerateObjects(set, "Beatmaps").Any(existing => DynamicRealmAccess.Get<Guid>(existing, "ID") == id))
                return;

            DynamicRealmAccess.AddToList(list, beatmap);
        }

        private static IRealmObjectBase createBeatmap(DynamicRealmSession session, OfficialBeatmapDto dto)
        {
            var beatmap = DynamicRealmAccess.Create(session.Realm, OfficialBaselineSchema.Beatmap, dto.ID);
            writeBeatmapFields(session, beatmap, dto);
            return beatmap;
        }

        private static void writeBeatmapFields(DynamicRealmSession session, IRealmObjectBase beatmap, OfficialBeatmapDto dto)
        {
            DynamicRealmAccess.Set(beatmap, OfficialBaselineSchema.Beatmap, "DifficultyName", dto.DifficultyName);
            DynamicRealmAccess.Set(beatmap, OfficialBaselineSchema.Beatmap, "Status", dto.StatusInt);
            DynamicRealmAccess.Set(beatmap, OfficialBaselineSchema.Beatmap, "OnlineID", dto.OnlineID);
            DynamicRealmAccess.Set(beatmap, OfficialBaselineSchema.Beatmap, "Length", dto.Length);
            DynamicRealmAccess.Set(beatmap, OfficialBaselineSchema.Beatmap, "BPM", dto.BPM);
            DynamicRealmAccess.Set(beatmap, OfficialBaselineSchema.Beatmap, "Hash", dto.Hash);
            DynamicRealmAccess.Set(beatmap, OfficialBaselineSchema.Beatmap, "StarRating", dto.StarRating);
            DynamicRealmAccess.Set(beatmap, OfficialBaselineSchema.Beatmap, "MD5Hash", dto.MD5Hash);
            DynamicRealmAccess.Set(beatmap, OfficialBaselineSchema.Beatmap, "OnlineMD5Hash", dto.OnlineMD5Hash);
            DynamicRealmAccess.Set(beatmap, OfficialBaselineSchema.Beatmap, "LastLocalUpdate", dto.LastLocalUpdate);
            DynamicRealmAccess.Set(beatmap, OfficialBaselineSchema.Beatmap, "LastOnlineUpdate", dto.LastOnlineUpdate);
            DynamicRealmAccess.Set(beatmap, OfficialBaselineSchema.Beatmap, "Hidden", false);
            DynamicRealmAccess.Set(beatmap, OfficialBaselineSchema.Beatmap, "EndTimeObjectCount", dto.EndTimeObjectCount);
            DynamicRealmAccess.Set(beatmap, OfficialBaselineSchema.Beatmap, "TotalObjectCount", dto.TotalObjectCount);
            DynamicRealmAccess.Set(beatmap, OfficialBaselineSchema.Beatmap, "LastPlayed", dto.LastPlayed);
            DynamicRealmAccess.Set(beatmap, OfficialBaselineSchema.Beatmap, "BeatDivisor", dto.BeatDivisor);
            DynamicRealmAccess.Set(beatmap, OfficialBaselineSchema.Beatmap, "EditorTimestamp", dto.EditorTimestamp);
            DynamicRealmAccess.Set(beatmap, OfficialBaselineSchema.Beatmap, "Ruleset", resolveRuleset(session, dto.RulesetShortName));

            var difficulty = createChild(session, beatmap, "Difficulty", OfficialBaselineSchema.BeatmapDifficulty);
            DynamicRealmAccess.Set(difficulty, OfficialBaselineSchema.BeatmapDifficulty, "DrainRate", dto.Difficulty.DrainRate);
            DynamicRealmAccess.Set(difficulty, OfficialBaselineSchema.BeatmapDifficulty, "CircleSize", dto.Difficulty.CircleSize);
            DynamicRealmAccess.Set(difficulty, OfficialBaselineSchema.BeatmapDifficulty, "OverallDifficulty", dto.Difficulty.OverallDifficulty);
            DynamicRealmAccess.Set(difficulty, OfficialBaselineSchema.BeatmapDifficulty, "ApproachRate", dto.Difficulty.ApproachRate);
            DynamicRealmAccess.Set(difficulty, OfficialBaselineSchema.BeatmapDifficulty, "SliderMultiplier", dto.Difficulty.SliderMultiplier);
            DynamicRealmAccess.Set(difficulty, OfficialBaselineSchema.BeatmapDifficulty, "SliderTickRate", dto.Difficulty.SliderTickRate);

            var metadata = createChild(session, beatmap, "Metadata", OfficialBaselineSchema.BeatmapMetadata);
            DynamicRealmAccess.Set(metadata, OfficialBaselineSchema.BeatmapMetadata, "Title", dto.Metadata.Title);
            DynamicRealmAccess.Set(metadata, OfficialBaselineSchema.BeatmapMetadata, "TitleUnicode", dto.Metadata.TitleUnicode);
            DynamicRealmAccess.Set(metadata, OfficialBaselineSchema.BeatmapMetadata, "Artist", dto.Metadata.Artist);
            DynamicRealmAccess.Set(metadata, OfficialBaselineSchema.BeatmapMetadata, "ArtistUnicode", dto.Metadata.ArtistUnicode);
            DynamicRealmAccess.Set(metadata, OfficialBaselineSchema.BeatmapMetadata, "Source", dto.Metadata.Source);
            DynamicRealmAccess.Set(metadata, OfficialBaselineSchema.BeatmapMetadata, "Tags", dto.Metadata.Tags);
            DynamicRealmAccess.Set(metadata, OfficialBaselineSchema.BeatmapMetadata, "PreviewTime", dto.Metadata.PreviewTime);
            DynamicRealmAccess.Set(metadata, OfficialBaselineSchema.BeatmapMetadata, "AudioFile", dto.Metadata.AudioFile);
            DynamicRealmAccess.Set(metadata, OfficialBaselineSchema.BeatmapMetadata, "BackgroundFile", dto.Metadata.BackgroundFile);

            var author = createChild(session, metadata, "Author", OfficialBaselineSchema.RealmUser);
            writeUser(author, dto.Metadata.Author);

            object? userTags = DynamicRealmAccess.GetListRaw(metadata, "UserTags");
            DynamicRealmAccess.ClearList(userTags);
            foreach (string tag in dto.Metadata.UserTags)
                DynamicRealmAccess.AddToList(userTags, tag);

            var settings = createChild(session, beatmap, "UserSettings", OfficialBaselineSchema.BeatmapUserSettings);
            DynamicRealmAccess.Set(settings, OfficialBaselineSchema.BeatmapUserSettings, "Offset", dto.UserSettings.Offset);
        }

        private static void upsertCollection(DynamicRealmSession session, EzColumnResolver ezColumns, OfficialCollectionDto dto)
        {
            if (!session.HasClass(OfficialBaselineSchema.BeatmapCollection))
                return;

            var existing = DynamicRealmAccess.Find(session.Realm, OfficialBaselineSchema.BeatmapCollection, dto.ID);
            var collectionEzValues = captureEzOnlyValues(ezColumns, OfficialBaselineSchema.BeatmapCollection, existing);
            if (existing != null)
                session.Realm.Remove(existing);

            var collection = DynamicRealmAccess.Create(session.Realm, OfficialBaselineSchema.BeatmapCollection, dto.ID);
            DynamicRealmAccess.Set(collection, OfficialBaselineSchema.BeatmapCollection, "Name", dto.Name);
            DynamicRealmAccess.Set(collection, OfficialBaselineSchema.BeatmapCollection, "LastModified", dto.LastModified);

            object? hashes = DynamicRealmAccess.GetListRaw(collection, "BeatmapMD5Hashes");
            DynamicRealmAccess.ClearList(hashes);
            foreach (string md5 in dto.BeatmapMD5Hashes)
                DynamicRealmAccess.AddToList(hashes, md5);

            restoreEzOnlyValues(ezColumns, OfficialBaselineSchema.BeatmapCollection, collection, collectionEzValues);
        }

        private static bool upsertSkin(DynamicRealmSession session, EzColumnResolver ezColumns, OfficialSkinDto dto)
        {
            if (!session.HasClass(OfficialBaselineSchema.Skin))
                return false;

            if (OfficialBaselineSchema.IsEzOnlySkin(dto.ID, dto.InstantiationInfo, dto.Name))
                return false;

            var existing = DynamicRealmAccess.Find(session.Realm, OfficialBaselineSchema.Skin, dto.ID);
            var skinEzValues = captureEzOnlyValues(ezColumns, OfficialBaselineSchema.Skin, existing);
            if (existing != null)
                session.Realm.Remove(existing);

            var skin = DynamicRealmAccess.Create(session.Realm, OfficialBaselineSchema.Skin, dto.ID);
            DynamicRealmAccess.Set(skin, OfficialBaselineSchema.Skin, "Name", dto.Name);
            DynamicRealmAccess.Set(skin, OfficialBaselineSchema.Skin, "Creator", dto.Creator);
            DynamicRealmAccess.Set(skin, OfficialBaselineSchema.Skin, "InstantiationInfo", dto.InstantiationInfo);
            DynamicRealmAccess.Set(skin, OfficialBaselineSchema.Skin, "Hash", dto.Hash);
            DynamicRealmAccess.Set(skin, OfficialBaselineSchema.Skin, "Protected", dto.Protected);
            DynamicRealmAccess.Set(skin, OfficialBaselineSchema.Skin, "DeletePending", false);
            linkFiles(session, skin, dto.Files);
            restoreEzOnlyValues(ezColumns, OfficialBaselineSchema.Skin, skin, skinEzValues);
            return true;
        }

        /// <summary>
        /// 成绩按 <c>BeatmapHash</c> 链接（与官方 <c>ScoreInfo.BeatmapInfo</c> 的契约一致：本地成绩与谱面生命周期解耦）。
        /// 目标缺该谱面、缺少归属规则集、或缺 <c>Score</c> 表时**不写入**，只计数并记录原因——
        /// 不落一条在目标端永远不可见的「悬空成绩」。
        /// </summary>
        private static bool upsertScore(
            DynamicRealmSession session,
            EzColumnResolver ezColumns,
            OfficialScoreDto dto,
            Dictionary<string, IRealmObjectBase> beatmapsByHash,
            SkipCollector skips)
        {
            if (!session.HasClass(OfficialBaselineSchema.Score))
            {
                skips.Add("目标库没有 Score 表（版本过旧）");
                return false;
            }

            if (string.IsNullOrWhiteSpace(dto.BeatmapHash))
            {
                skips.Add("成绩没有谱写面 Hash，无法链接谱面");
                return false;
            }

            if (!beatmapsByHash.TryGetValue(dto.BeatmapHash, out var beatmap))
            {
                skips.Add($"目标库缺少该成绩对应的谱面（Hash {shortHash(dto.BeatmapHash)}）");
                return false;
            }

            if (tryResolveScoreRuleset(session, dto.RulesetShortName) is not { } ruleset)
            {
                skips.Add($"目标库没有规则集 {dto.RulesetShortName}（Ez 专用规则集的成绩需要先在目标端具备该规则集）");
                return false;
            }

            var existing = DynamicRealmAccess.Find(session.Realm, OfficialBaselineSchema.Score, dto.ID);
            var scoreEzValues = captureEzOnlyValues(ezColumns, OfficialBaselineSchema.Score, existing);
            if (existing != null)
                session.Realm.Remove(existing);

            var score = DynamicRealmAccess.Create(session.Realm, OfficialBaselineSchema.Score, dto.ID);
            DynamicRealmAccess.Set(score, OfficialBaselineSchema.Score, "BeatmapInfo", beatmap);
            DynamicRealmAccess.Set(score, OfficialBaselineSchema.Score, "ClientVersion", dto.ClientVersion);
            DynamicRealmAccess.Set(score, OfficialBaselineSchema.Score, "BeatmapHash", dto.BeatmapHash);
            DynamicRealmAccess.Set(score, OfficialBaselineSchema.Score, "Ruleset", ruleset);
            DynamicRealmAccess.Set(score, OfficialBaselineSchema.Score, "Hash", dto.Hash);
            DynamicRealmAccess.Set(score, OfficialBaselineSchema.Score, "DeletePending", false);
            DynamicRealmAccess.Set(score, OfficialBaselineSchema.Score, "TotalScore", dto.TotalScore);
            DynamicRealmAccess.Set(score, OfficialBaselineSchema.Score, "TotalScoreWithoutMods", dto.TotalScoreWithoutMods);
            DynamicRealmAccess.Set(score, OfficialBaselineSchema.Score, "TotalScoreVersion", dto.TotalScoreVersion);
            DynamicRealmAccess.Set(score, OfficialBaselineSchema.Score, "LegacyTotalScore", dto.LegacyTotalScore);
            DynamicRealmAccess.Set(score, OfficialBaselineSchema.Score, "BackgroundReprocessingFailed", dto.BackgroundReprocessingFailed);
            DynamicRealmAccess.Set(score, OfficialBaselineSchema.Score, "MaxCombo", dto.MaxCombo);
            DynamicRealmAccess.Set(score, OfficialBaselineSchema.Score, "Accuracy", dto.Accuracy);
            DynamicRealmAccess.Set(score, OfficialBaselineSchema.Score, "Date", dto.Date);
            DynamicRealmAccess.Set(score, OfficialBaselineSchema.Score, "PP", dto.PP);
            DynamicRealmAccess.Set(score, OfficialBaselineSchema.Score, "OnlineID", dto.OnlineID);
            DynamicRealmAccess.Set(score, OfficialBaselineSchema.Score, "LegacyOnlineID", dto.LegacyOnlineID);
            DynamicRealmAccess.Set(score, OfficialBaselineSchema.Score, "Mods", dto.ModsJson);
            DynamicRealmAccess.Set(score, OfficialBaselineSchema.Score, "Statistics", dto.StatisticsJson);
            DynamicRealmAccess.Set(score, OfficialBaselineSchema.Score, "MaximumStatistics", dto.MaximumStatisticsJson);
            DynamicRealmAccess.Set(score, OfficialBaselineSchema.Score, "Rank", dto.RankInt);
            DynamicRealmAccess.Set(score, OfficialBaselineSchema.Score, "Combo", dto.Combo);
            DynamicRealmAccess.Set(score, OfficialBaselineSchema.Score, "IsLegacyScore", dto.IsLegacyScore);

            var user = createChild(session, score, "User", OfficialBaselineSchema.RealmUser);
            writeUser(user, dto.User);

            object? pauses = DynamicRealmAccess.GetListRaw(score, "Pauses");
            DynamicRealmAccess.ClearList(pauses);
            foreach (int pause in dto.Pauses)
                DynamicRealmAccess.AddToList(pauses, pause);

            linkFiles(session, score, dto.Files);
            restoreEzOnlyValues(ezColumns, OfficialBaselineSchema.Score, score, scoreEzValues);
            return true;
        }

        /// <summary>
        /// <c>Hash → 难度</c> 索引。同 Hash 只保留首次出现的行，避免同谱面多份本地行时反复改写链接目标。
        /// </summary>
        private static Dictionary<string, IRealmObjectBase> buildBeatmapHashIndex(DynamicRealmSession session)
        {
            var index = new Dictionary<string, IRealmObjectBase>(StringComparer.Ordinal);

            if (!session.HasClass(OfficialBaselineSchema.Beatmap))
                return index;

            foreach (var beatmap in DynamicRealmAccess.All(session.Realm, OfficialBaselineSchema.Beatmap))
            {
                if (DynamicRealmAccess.Get<bool>(beatmap, "Hidden"))
                    continue;

                string hash = DynamicRealmAccess.GetString(beatmap, "Hash");
                if (!string.IsNullOrEmpty(hash))
                    index.TryAdd(hash, beatmap);
            }

            return index;
        }

        /// <summary>
        /// 成绩的规则集：目标已有同名行则复用；目标没有且该 ShortName 属 Ez 专用（diva / bms）时返回 null，
        /// 由调用方跳过——不往目标库里凭空插 Ez 规则集行。
        /// </summary>
        private static IRealmObjectBase? tryResolveScoreRuleset(DynamicRealmSession session, string shortName)
        {
            if (!session.HasClass(OfficialBaselineSchema.Ruleset))
                return null;

            if (!string.IsNullOrWhiteSpace(shortName)
                && DynamicRealmAccess.Find(session.Realm, OfficialBaselineSchema.Ruleset, shortName) is { } existing)
            {
                return existing;
            }

            return OfficialBaselineSchema.IsEzOnlyRuleset(shortName) ? null : resolveRuleset(session, shortName);
        }

        private static string shortHash(string hash) =>
            hash.Length <= 8 ? hash : hash[..8];

        private static IRealmObjectBase createChild(DynamicRealmSession session, IRealmObjectBase parent, string property, string className)
        {
            try
            {
                return session.Realm.DynamicApi.CreateEmbeddedObjectForProperty(parent, property);
            }
            catch (ArgumentException)
            {
                var child = DynamicRealmAccess.Create(session.Realm, className);
                string parentClass = parent.ObjectSchema?.Name ?? OfficialBaselineSchema.Beatmap;
                DynamicRealmAccess.Set(parent, parentClass, property, child);
                return child;
            }
        }

        private static IRealmObjectBase resolveRuleset(DynamicRealmSession session, string shortName)
        {
            if (string.IsNullOrWhiteSpace(shortName))
                shortName = "osu";

            var existing = DynamicRealmAccess.Find(session.Realm, OfficialBaselineSchema.Ruleset, shortName);
            if (existing != null)
                return existing;

            var created = DynamicRealmAccess.Create(session.Realm, OfficialBaselineSchema.Ruleset, shortName);
            DynamicRealmAccess.Set(created, OfficialBaselineSchema.Ruleset, "Name", shortName);
            DynamicRealmAccess.Set(created, OfficialBaselineSchema.Ruleset, "InstantiationInfo", string.Empty);
            DynamicRealmAccess.Set(created, OfficialBaselineSchema.Ruleset, "Available", true);
            return created;
        }

        private static void linkFiles(DynamicRealmSession session, IRealmObjectBase owner, IReadOnlyList<OfficialNamedFileDto> files)
        {
            if (!session.HasClass(OfficialBaselineSchema.File))
                return;

            object? list = DynamicRealmAccess.GetListRaw(owner, "Files");
            DynamicRealmAccess.ClearList(list);

            foreach (var usageDto in files)
            {
                if (string.IsNullOrWhiteSpace(usageDto.Hash))
                    continue;

                var file = DynamicRealmAccess.Find(session.Realm, OfficialBaselineSchema.File, usageDto.Hash)
                           ?? DynamicRealmAccess.Create(session.Realm, OfficialBaselineSchema.File, usageDto.Hash);

                if (list == null)
                    continue;

                var usage = session.Realm.DynamicApi.AddEmbeddedObjectToList(list);
                DynamicRealmAccess.Set(usage, OfficialBaselineSchema.NamedFileUsage, "File", file);
                DynamicRealmAccess.Set(usage, OfficialBaselineSchema.NamedFileUsage, "Filename", usageDto.Filename);
            }
        }

        private static void writeUser(IRealmObjectBase user, OfficialRealmUserDto dto)
        {
            DynamicRealmAccess.Set(user, OfficialBaselineSchema.RealmUser, "OnlineID", dto.OnlineID);
            DynamicRealmAccess.Set(user, OfficialBaselineSchema.RealmUser, "Username", dto.Username);
            DynamicRealmAccess.Set(user, OfficialBaselineSchema.RealmUser, "CountryCode", dto.CountryString);
        }

        /// <summary>按原因去重的跳过计数；原因用于展示，因此设上限避免刷屏。</summary>
        private sealed class SkipCollector
        {
            private const int max_distinct_reasons = 5;

            private readonly List<string> reasons = new List<string>();

            public int Count { get; private set; }

            public IReadOnlyList<string> Reasons => reasons;

            public void Add(string reason)
            {
                Count++;

                if (reasons.Contains(reason, StringComparer.Ordinal))
                    return;

                if (reasons.Count < max_distinct_reasons)
                    reasons.Add(reason);
            }
        }
    }
}
