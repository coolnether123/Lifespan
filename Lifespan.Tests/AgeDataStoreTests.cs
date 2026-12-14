using System;
using System.Security;
using ModAPI.Core;
using ModAPI.Persistence;
using Moq;
using NUnit.Framework;

namespace Lifespan.Tests
{
    public class AgeDataStoreTests
    {
        private const string Populated = "{\"ages\":[{\"id\":2,\"weeks\":832},{\"id\":3,\"weeks\":676},{\"id\":4,\"weeks\":0},{\"id\":-1,\"weeks\":10},{\"id\":5,\"weeks\":-1},{\"id\":6}]}";
        private string _currentNativeSave;
        private AgeDataStore _store;
        private AgeDataSerializable _container;
        private IModPersistenceLifecycle _lifecycle;

        [SetUp]
        public void SetUp()
        {
            var saveSystem = new Mock<ISaveSystem>();
            var context = new Mock<IPluginContext>();
            context.SetupGet(c => c.Mod).Returns(new ModEntry { Id = "coolnether123.Lifespan" });
            context.SetupGet(c => c.Log).Returns(Mock.Of<IModLogger>());
            context.SetupGet(c => c.SaveSystem).Returns(saveSystem.Object);
            _store = new AgeDataStore(context.Object, () => _currentNativeSave);
            _container = (AgeDataSerializable)saveSystem.Invocations[0].Arguments[1];
            _lifecycle = (IModPersistenceLifecycle)_container;
        }

        [Test]
        public void LoadsValidatedNativeRowsBeforeRestoringTracker()
        {
            _container.lastProcessedAgingWeek = 12;
            _currentNativeSave = NativeSave(Populated);
            AgeData loaded = null;
            _store.ConfigurePersistenceLifecycle(null, () => loaded = _store.Load(), null);
            _lifecycle.RestoreAfterLoad(null);
            Assert.That(loaded.familyMemberAges, Has.Count.EqualTo(3));
            Assert.That(loaded.familyMemberAges[2], Is.EqualTo(832));
            Assert.That(loaded.familyMemberAges[3], Is.EqualTo(676));
            Assert.That(loaded.familyMemberAges[4], Is.Zero);
            Assert.That(loaded.lastProcessedAgingWeek, Is.EqualTo(12));
        }

        [Test]
        public void ImportsCompleteEmbeddedRecord()
        {
            _currentNativeSave = NativeSave(@"{
                ""ages"":[{""id"":2,""weeks"":520}],
                ""externalAges"":[{""id"":3,""weeks"":780}],
                ""deathAges"":[{""id"":4,""weeks"":3200}],
                ""deathDays"":[{""id"":4,""weeks"":70}],
                ""illnesses"":[{""id"":2,""illnessIds"":[""flu""]}],
                ""greyProfiles"":[{""id"":2,""profile"":{""OriginalColor"":[0.5],""StartAgeWeeks"":2100}}],
                ""developmentGenes"":[{""id"":2,""gene"":{""PreAdultPotential"":7}}],
                ""onsetData"":[{""id"":2,""onsetWeeks"":[{""key"":""flu"",""value"":506}]}],
                ""triggeredMilestones"":[{""id"":2,""keys"":[""school""]}],
                ""lastBirthdays"":[{""id"":2,""year"":10}],
                ""dialogueHistory"":[{""key"":""birthday"",""hashes"":[42]}],
                ""pendingDeaths"":[{""id"":5,""reason"":""age"",""targetDay"":85,""surge"":true,
                    ""remainingSeconds"":1.5,""radioConfirmed"":true}],
                ""lastProcessedAgingWeek"":11
            }".Replace("\r", "").Replace("\n", ""));
            _lifecycle.RestoreAfterLoad(null);
            var data = _store.Load();
            Assert.AreEqual(520, data.familyMemberAges[2]);
            Assert.AreEqual(780, data.externalCharacterAges[3]);
            Assert.AreEqual(3200, data.deceasedDeathAges[4]);
            Assert.AreEqual(70, data.deceasedDeathDays[4]);
            Assert.Contains("flu", data.elderIllnesses[2]);
            Assert.AreEqual(0.5f, data.greyProfiles[2].OriginalColor[0]);
            Assert.AreEqual(2100, data.greyProfiles[2].StartAgeWeeks);
            Assert.AreEqual(7, data.developmentGenes[2].PreAdultPotential);
            Assert.AreEqual(506, data.onsetTiming[2]["flu"]);
            Assert.That(data.triggeredMilestones[2], Does.Contain("school"));
            Assert.AreEqual(10, data.lastBirthdayYear[2]);
            Assert.That(data.dialogueHistory["birthday"], Does.Contain(42));
            var pending = data.pendingDeaths[0];
            Assert.AreEqual(5, pending.id);
            Assert.AreEqual("age", pending.reason);
            Assert.AreEqual(85, pending.targetDay);
            Assert.IsTrue(pending.surge);
            Assert.AreEqual(1.5f, pending.remainingSeconds);
            Assert.IsTrue(pending.radioConfirmed);
            Assert.AreEqual(11, data.lastProcessedAgingWeek);
        }

        [Test]
        public void ReloadPrefersSidecarAndAnotherSlotCannotInheritNativeRows()
        {
            _currentNativeSave = NativeSave(Populated);
            _lifecycle.RestoreAfterLoad(null);
            Assert.That(_store.Load().familyMemberAges[2], Is.EqualTo(832));
            var sidecar = _store.Load();
            sidecar.familyMemberAges[2] = 833;
            _container.CopyFrom(sidecar);
            _lifecycle.RestoreAfterLoad(null);
            Assert.That(_store.Load().familyMemberAges[2], Is.EqualTo(833));

            // SMM restores registered defaults before each new slot.
            _container.Clear();
            _currentNativeSave = NativeSave("{\"ages\":[{\"id\":2,\"weeks\":312}]}");
            _lifecycle.RestoreAfterLoad(null);
            Assert.That(_store.Load().familyMemberAges[2], Is.EqualTo(312));
        }

        [TestCase(null)]
        [TestCase("{}")]
        [TestCase("{\"ages\":[]}")]
        public void EmptyOrMissingNativePayloadLeavesNoAgeRecord(string record)
        {
            _currentNativeSave = NativeSave(record);
            _lifecycle.RestoreAfterLoad(null);
            Assert.That(_store.HasSavedData, Is.False);
            Assert.That(((IModPersistenceWriteGuard)_container).CanWrite, Is.False);
        }

        [Test]
        public void InvalidOrNullRowsDoNotMakeASnapshotWritable()
        {
            _container.ages.Add(null);
            _container.ages.Add(new AgeEntry { id = -1, weeks = 520 });
            _container.externalAges.Add(new AgeEntry { id = 2, weeks = -1 });
            Assert.That(((IModPersistenceWriteGuard)_container).CanWrite, Is.False);
        }

        private static string NativeSave(string record)
        {
            string group = string.Empty;
            if (record != null)
            {
                string json = "{\"entries\":[{\"key\":\"LifeSpan.AgeData\",\"value\":\"" +
                    record.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"}]}";
                group = "<ModAPI_Data><mods size=\"1\"><i0><id>Coolnether123.Lifespan</id><payload>" +
                    SecurityElement.Escape(json) + "</payload></i0></mods></ModAPI_Data>";
            }
            return "<root><SaveInfo />" + group + "</root>";
        }
    }
}
