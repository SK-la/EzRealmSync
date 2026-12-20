using NUnit.Framework;
using osu.Game.EzRealmSync.Models;
using osu.Game.EzRealmSync.Realm;

namespace osu.Game.EzRealmSync.Tests
{
    [TestFixture]
    public class RealmDiffEngineTest
    {
        private static readonly Guid setA = Guid.Parse("11111111-1111-1111-1111-111111111111");
        private static readonly Guid setB = Guid.Parse("22222222-2222-2222-2222-222222222222");
        private static readonly Guid bmOnlyEz = Guid.Parse("33333333-3333-3333-3333-333333333333");
        private static readonly Guid bmConflict = Guid.Parse("44444444-4444-4444-4444-444444444444");

        [Test]
        public void Compare_source_only_target_only_and_conflicted()
        {
            var source = new RealmDiffSnapshot
            {
                Entities = new[]
                {
                    entity(setA, EntityKind.BeatmapSet, "hash-a", "Title A"),
                    entity(bmOnlyEz, EntityKind.Beatmap, "only-ez", "Ez Only", ruleset: "osu"),
                    entity(bmConflict, EntityKind.Beatmap, "conflict-src", "Same", ruleset: "osu"),
                },
            };

            var target = new RealmDiffSnapshot
            {
                Entities = new[]
                {
                    entity(setB, EntityKind.BeatmapSet, "hash-b", "Title B"),
                    entity(bmConflict, EntityKind.Beatmap, "conflict-dst", "Same", ruleset: "mania"),
                },
            };

            var result = RealmDiffEngine.Compare(source, target, Array.Empty<EntityKind>());

            Assert.That(result.SourceOnly.Select(i => i.Id), Is.EquivalentTo(new[] { setA, bmOnlyEz }));
            Assert.That(result.TargetOnly.Select(i => i.Id), Is.EquivalentTo(new[] { setB }));
            Assert.That(result.Conflicted, Has.Count.EqualTo(1));
            Assert.That(result.Conflicted[0].Id, Is.EqualTo(bmConflict));
            Assert.That(result.Conflicted[0].CanApplyToTarget, Is.False);
        }

        [Test]
        public void Compare_respects_entity_kind_filter()
        {
            var source = new RealmDiffSnapshot
            {
                Entities = new[]
                {
                    entity(setA, EntityKind.BeatmapSet, "a", "Set"),
                    entity(bmOnlyEz, EntityKind.Beatmap, "b", "Bm"),
                },
            };

            var target = new RealmDiffSnapshot { Entities = Array.Empty<RealmDiffEntity>() };

            var result = RealmDiffEngine.Compare(source, target, new[] { EntityKind.Beatmap });

            Assert.That(result.SourceOnly, Has.Count.EqualTo(1));
            Assert.That(result.SourceOnly[0].EntityKind, Is.EqualTo(EntityKind.Beatmap));
        }

        [Test]
        public void Compare_matches_entities_with_different_ids_by_content_hash()
        {
            var sourceId = Guid.Parse("55555555-5555-5555-5555-555555555555");
            var targetId = Guid.Parse("66666666-6666-6666-6666-666666666666");
            var source = new RealmDiffSnapshot
            {
                Entities = new[] { entity(sourceId, EntityKind.Beatmap, "sha256-content", "Same", ruleset: "osu") },
            };
            var target = new RealmDiffSnapshot
            {
                Entities = new[] { entity(targetId, EntityKind.Beatmap, "sha256-content", "Same", ruleset: "osu") },
            };

            var result = RealmDiffEngine.Compare(source, target, Array.Empty<EntityKind>());

            Assert.That(result.SourceOnly, Is.Empty);
            Assert.That(result.TargetOnly, Is.Empty);
            Assert.That(result.Conflicted, Is.Empty);
        }

        [Test]
        public void Compare_all_ignores_parent_set_hash_and_matches_overlapping_difficulties()
        {
            var sourceDiffId = Guid.Parse("99999999-9999-9999-9999-999999999991");
            var targetDiffId = Guid.Parse("99999999-9999-9999-9999-999999999992");
            var extraDiffId = Guid.Parse("99999999-9999-9999-9999-999999999993");

            var source = new RealmDiffSnapshot
            {
                Entities = new[]
                {
                    entity(setA, EntityKind.BeatmapSet, "set-hash-before-removal", "Set"),
                    entity(sourceDiffId, EntityKind.Beatmap, "same-difficulty-content", "Normal", ruleset: "osu"),
                    entity(extraDiffId, EntityKind.Beatmap, "source-only-difficulty", "Hard", ruleset: "osu"),
                },
            };
            var target = new RealmDiffSnapshot
            {
                Entities = new[]
                {
                    entity(setB, EntityKind.BeatmapSet, "set-hash-after-removal", "Set"),
                    entity(targetDiffId, EntityKind.Beatmap, "same-difficulty-content", "Normal", ruleset: "osu"),
                },
            };

            var kinds = RealmSetCompareHelper.ToEntityKinds(EntityKindFilter.All);
            var result = RealmDiffEngine.Compare(source, target, kinds);

            Assert.That(result.SourceOnly.Select(i => i.Id), Is.EqualTo(new[] { extraDiffId }));
            Assert.That(result.TargetOnly, Is.Empty);
            Assert.That(result.Conflicted, Is.Empty);
        }

        [Test]
        public void Compare_reports_conflict_for_hash_matched_entities_with_different_content_metadata()
        {
            var sourceId = Guid.Parse("77777777-7777-7777-7777-777777777777");
            var targetId = Guid.Parse("88888888-8888-8888-8888-888888888888");
            var source = new RealmDiffSnapshot
            {
                Entities = new[] { entity(sourceId, EntityKind.Beatmap, "sha256-content", "Same", ruleset: "osu") },
            };
            var target = new RealmDiffSnapshot
            {
                Entities = new[] { entity(targetId, EntityKind.Beatmap, "sha256-content", "Same", ruleset: "mania") },
            };

            var result = RealmDiffEngine.Compare(source, target, Array.Empty<EntityKind>());

            Assert.That(result.SourceOnly, Is.Empty);
            Assert.That(result.TargetOnly, Is.Empty);
            Assert.That(result.Conflicted, Has.Count.EqualTo(1));
            Assert.That(result.Conflicted[0].Id, Is.EqualTo(targetId));
        }

        private static RealmDiffEntity entity(Guid id, EntityKind kind, string hash, string title, string ruleset = "") => new RealmDiffEntity
        {
            Id = id,
            EntityKind = kind,
            Hash = hash,
            Title = title,
            Ruleset = ruleset,
        };
    }
}
