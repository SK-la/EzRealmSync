using NUnit.Framework;
using osu.Game.EzRealmSync.Contracts;
using osu.Game.EzRealmSync.Realm;
using osu.Game.EzRealmSync.Realm.Dynamic;
using osu.Game.EzRealmSync.Tests.TestInfrastructure;

namespace osu.Game.EzRealmSync.Tests
{
    /// <summary>
    /// 手抄的官方 schema 镜像（<c>osu.Game.EzRealmSync.OfficialSchema</c>，经 OfficialWrite Worker 落成
    /// 「官方参考库」）是测试侧的地基：造官方参考库、给「转回官方版」当 schema 事实来源都靠它。它也最容易
    /// 悄悄漂——官方加一列、给某列补上非空约束，镜像不跟着改就只能等某个用例偶然炸出来。缺
    /// <c>[Required]</c> 就是这么暴露的：产物被官方只读打开直接失败（<c>has been made required</c>）。
    ///
    /// 所以这里拿**官方包自带模型**当独立事实源，把参考库的存盘 schema 逐列钉死。比的是存盘 schema 而不是
    /// 模型 schema：模型侧多出来的反向链接列官方客户端根本不写进文件，混进来会得到假差异。
    ///
    /// 51 与 52 的差别只有「52 多一张 <c>RealmOnlineAsset</c> 表、<c>Score.BeatmapHash</c> 多一个索引」
    /// （已用官方 51 真库样本与官方 52 包对拍确认）；53 在此基础上为 <c>BeatmapSet</c> 增加
    /// <c>OnlineOffset</c>。51/52 共用一组模型，53 的互相关联模型单独声明以保持旧版 schema 正确。
    /// </summary>
    [TestFixture]
    public class OfficialMirrorSchemaParityTest
    {
        private const int official_upstream_51 = 51;
        private const int official_upstream_52 = 52;
        private const int official_upstream_53 = 53;

        [Test]
        public void Mirror_53_matches_the_official_package_schema()
        {
            var real = OfficialDllVerifierProcess.DumpOfficialSchema();

            Assert.That(
                real.DeclaredSchemaVersion,
                Is.EqualTo(official_upstream_53),
                "官方包声明的版本与本用例假设不一致，本用例的参考版本要跟着改。");

            RealmSchemaSnapshot mirror = runMirror(official_upstream_53);

            Assert.That(
                mirror.FindDifferences(real.Snapshot),
                Is.Empty,
                "官方 53 的镜像 schema 与官方包自带 schema 不一致：该更新 osu.Game.EzRealmSync.OfficialSchema 了。");
        }

        [Test]
        public void Mirror_51_is_the_52_mirror_without_the_class_fifty_two_added()
        {
            RealmSchemaSnapshot mirror51 = runMirror(official_upstream_51);
            RealmSchemaSnapshot mirror52 = runMirror(official_upstream_52);

            // 51 的镜像 = 52 的镜像去掉 52 才有的表。这条只钉版本映射：51 逐列对不对由上面那条传递保证
            // （52 与官方包完全一致，而两边只差这一张表）。
            Assert.That(
                mirror51.FindDifferences(mirror52),
                Is.EquivalentTo(new[] { $"类 RealmOnlineAsset：另一份有、本份没有" }),
                "官方 51 参考库与 52 参考库的差别不止 52 新增的表。");
        }

        [Test]
        public void Mirror_53_is_the_52_mirror_plus_beatmap_set_online_offset()
        {
            RealmSchemaSnapshot mirror52 = runMirror(official_upstream_52);
            RealmSchemaSnapshot mirror53 = runMirror(official_upstream_53);

            Assert.That(
                mirror52.FindDifferences(mirror53),
                Is.EquivalentTo(new[] { "BeatmapSet.OnlineOffset：另一份有、本份没有" }),
                "官方 53 的 schema 与 52 的差别应只有 BeatmapSet.OnlineOffset。");
        }

        [Test]
        public void Mirror_53_writer_browse_and_diff_readers_round_trip_beatmap_records()
        {
            string root = Path.Combine(Path.GetTempPath(), "EzRealmSyncMirror53RoundTrip", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);

            try
            {
                string realmPath = Path.Combine(root, "upstream-53.realm");
                Guid setId = Guid.NewGuid();
                Guid beatmapId = Guid.NewGuid();
                Guid scoreId = Guid.NewGuid();

                OfficialWorkerProcess.Run(new OfficialConvertJob
                {
                    TargetUpstreamSchema = official_upstream_53,
                    TargetRealmPath = realmPath,
                    Rulesets = [new OfficialRulesetDto { ShortName = "osu", OnlineID = 0, Name = "osu!" }],
                    BeatmapSets =
                    [
                        new OfficialBeatmapSetDto
                        {
                            ID = setId,
                            Hash = "schema-53-set-hash",
                            DateAdded = DateTimeOffset.UtcNow,
                            OnlineOffset = 17,
                            Beatmaps =
                            [
                                new OfficialBeatmapDto
                                {
                                    ID = beatmapId,
                                    RulesetShortName = "osu",
                                    DifficultyName = "Normal",
                                    Hash = "schema-53-beatmap-hash",
                                    MD5Hash = "schema-53-md5",
                                    Metadata = new OfficialBeatmapMetadataDto
                                    {
                                        Title = "Schema 53 round trip",
                                        Artist = "Test artist",
                                    },
                                },
                            ],
                        },
                    ],
                    Scores =
                    [
                        new OfficialScoreDto
                        {
                            ID = scoreId,
                            BeatmapHash = "schema-53-beatmap-hash",
                            RulesetShortName = "osu",
                            Hash = "schema-53-score-hash",
                            Date = DateTimeOffset.UtcNow,
                        },
                    ],
                });

                var read = OfficialWorkerProcess.Read(new RealmReadJob
                {
                    RealmFilePath = realmPath,
                    PinnedDiskSchemaVersion = official_upstream_53,
                    Profile = "official",
                });

                Assert.That(read.Entities, Has.Some.Matches<RealmDiffEntityDto>(entity => entity != null
                    && entity.EntityKind == "BeatmapSet" && entity.Id == setId && entity.Hash == "schema-53-set-hash"));
                Assert.That(read.Entities, Has.Some.Matches<RealmDiffEntityDto>(entity => entity != null
                    && entity.EntityKind == "Beatmap" && entity.Id == beatmapId && entity.Hash == "schema-53-beatmap-hash"));
                Assert.That(read.Entities, Has.Some.Matches<RealmDiffEntityDto>(entity => entity != null
                    && entity.EntityKind == "Score" && entity.Id == scoreId && entity.Title == "Schema 53 round trip"));

                var browse = OfficialWorkerProcess.Browse(new RealmBrowseJob
                {
                    RealmFilePath = realmPath,
                    PinnedDiskSchemaVersion = official_upstream_53,
                    Profile = "official",
                    RealmId = "schema-53",
                    DisplayName = "Schema 53 round trip",
                });

                RealmBrowseSnapshotDto snapshot = browse.Snapshot ?? throw new InvalidOperationException("browse reader did not return a snapshot.");

                Assert.That(snapshot.Classes.Single(group => group.Class == "BeatmapSet").Rows,
                    Has.Some.Matches<RealmBrowseRowDto>(row => row != null && row.Id == setId && row.Cells["Hash"] == "schema-53-set-hash"));
                Assert.That(snapshot.Classes.Single(group => group.Class == "Beatmap").Rows,
                    Has.Some.Matches<RealmBrowseRowDto>(row => row != null && row.Id == beatmapId && row.Cells["Hash"] == "schema-53-beatmap-hash"));
                Assert.That(snapshot.Classes.Single(group => group.Class == "BeatmapSet").Rows,
                    Has.Some.Matches<RealmBrowseRowDto>(row => row != null && row.Id == setId && row.Cells["OnlineOffset"] == "17"));
            }
            finally
            {
                try
                {
                    Directory.Delete(root, recursive: true);
                }
                catch
                {
                    // Temporary file cleanup does not affect the test result.
                }
            }
        }

        /// <summary>让 OfficialWrite Worker 按目标版本落一份官方参考库，读回它存盘的 schema。</summary>
        private static RealmSchemaSnapshot runMirror(int upstream)
        {
            if (!OfficialDllVerifierProcess.VerifierAvailable)
                Assert.Ignore($"DllVerifier 未构建：{OfficialDllVerifierProcess.ResolveVerifierPathForTests()}");

            string worker = OfficialWorkerProcess.ResolveWorkerExecutablePathForTests();

            if (!File.Exists(worker))
                Assert.Ignore($"OfficialWrite Worker 未复制到测试输出，无法造官方参考库：{worker}");

            string root = Path.Combine(Path.GetTempPath(), "EzRealmSyncMirrorSchema", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);

            try
            {
                string mirrorPath = Path.Combine(root, "official.realm");

                OfficialWorkerProcess.Run(new OfficialConvertJob
                {
                    TargetUpstreamSchema = upstream,
                    TargetRealmPath = mirrorPath,
                    Rulesets = [new OfficialRulesetDto { ShortName = "osu", OnlineID = 0, Name = "osu!" }],
                });

                Assert.That(RealmDiskSchemaReader.TryReadSchemaVersion(mirrorPath), Is.EqualTo(upstream), "参考库没落成目标版本。");

                return OfficialDllVerifierProcess.DumpFileSchema(mirrorPath).Snapshot;
            }
            finally
            {
                try
                {
                    Directory.Delete(root, recursive: true);
                }
                catch
                {
                    // 临时目录清理失败不影响验收结论。
                }
            }
        }
    }
}
