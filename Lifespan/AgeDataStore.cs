using System;
using System.Collections.Generic;
using System.Xml;
using ModAPI.Core;
using ModAPI.Persistence;
using ModAPI.Reflection;
using ModAPI.Util;

namespace Lifespan
{
    internal interface IAgeDataStore
    {
        bool HasSavedData { get; }
        AgeData Load();
        void Save(AgeData data);
        void Clear();
    }

    internal sealed class AgeDataStore : IAgeDataStore
    {
        public const string SaveKey = "LifeSpan.AgeData";

        private readonly IModLogger _log;
        private readonly AgePersistenceContainer _container;
        private readonly string _modId;
        private readonly Func<string> _readNativeSave;
        private Action _prepareForSave;
        private Action _restoreAfterLoad;
        private Func<bool> _validateAfterLoad;

        public AgeDataStore(IPluginContext ctx) : this(ctx, ReadActiveNativeSave)
        {
        }

        internal AgeDataStore(IPluginContext ctx, Func<string> readNativeSave)
        {
            _log = ctx.Log;
            _modId = ctx.Mod?.Id;
            _readNativeSave = readNativeSave;
            _container = new AgePersistenceContainer(this);
            ctx.SaveSystem.RegisterModData(SaveKey, _container);
            _log.Debug("[AgeTracker] Save container registered: " + SaveKey);
        }

        public void ConfigurePersistenceLifecycle(Action prepareForSave, Action restoreAfterLoad, Func<bool> validateAfterLoad)
        {
            _prepareForSave = prepareForSave;
            _restoreAfterLoad = restoreAfterLoad;
            _validateAfterLoad = validateAfterLoad;
        }

        public bool HasSavedData => _container.HasAnyData();

        public AgeData Load()
        {
            return AgeData.FromSerializable(_container);
        }

        public void Save(AgeData data)
        {
            _container.CopyFrom(data);
        }

        public void Clear()
        {
            _container.Clear();
        }

        private static string ReadActiveNativeSave()
        {
            SaveData data;
            return Safe.TryGetField(SaveManager.instance, "m_data", out data) && data != null && !data.isSaving
                ? data.GetString()
                : null;
        }

        private void ImportNativeAges()
        {
            if (_container.CanWrite || string.IsNullOrEmpty(_modId))
                return;

            string nativeSave = _readNativeSave();
            if (string.IsNullOrEmpty(nativeSave))
                return;

            var document = new XmlDocument { XmlResolver = null };
            document.LoadXml(nativeSave);
            foreach (XmlNode mod in document.SelectNodes("/root/ModAPI_Data/mods/*"))
            {
                if (!string.Equals(mod["id"]?.InnerText, _modId, StringComparison.OrdinalIgnoreCase))
                    continue;

                ManualJsonObject envelope;
                string error;
                if (!ManualJson.TryParseObject(mod["payload"]?.InnerText, out envelope, out error))
                    return;

                var entries = envelope.GetArray("entries");
                if (entries == null)
                    return;

                foreach (ManualJsonValue entry in entries.Items)
                {
                    var item = entry.ObjectValue;
                    if (!string.Equals(item?.GetString("key", null), SaveKey, StringComparison.OrdinalIgnoreCase))
                        continue;

                    ManualJsonObject ages;
                    if (!ManualJson.TryParseObject(item.GetString("value", null), out ages, out error))
                        return;

                    ReadAgeRows(ages.GetArray("ages"), _container.ages);
                    ReadAgeRows(ages.GetArray("externalAges"), _container.externalAges);
                    ReadAgeRows(ages.GetArray("deathAges"), _container.deathAges);
                    if (_container.CanWrite)
                    {
                        ReadAgeRows(ages.GetArray("deathDays"), _container.deathDays);
                        _log.Info("[AgeTracker] Imported native Lifespan age records into the active slot.");
                    }
                    return;
                }
            }
        }

        private static void ReadAgeRows(ManualJsonArray rows, List<AgeEntry> target)
        {
            if (rows == null)
                return;

            foreach (ManualJsonValue value in rows.Items)
            {
                var row = value.ObjectValue;
                if (row == null)
                    continue;

                int id = row.GetInt("id", -1);
                int weeks = row.GetInt("weeks", -1);
                if (id >= 0 && weeks >= 0)
                    target.Add(new AgeEntry { id = id, weeks = weeks });
            }
        }

        private sealed class AgePersistenceContainer : AgeDataSerializable, IModPersistenceLifecycle, IModPersistenceWriteGuard
        {
            private readonly AgeDataStore owner;

            internal AgePersistenceContainer(AgeDataStore owner)
            {
                this.owner = owner;
            }

            public bool CanWrite => HasAgeRows(ages) || HasAgeRows(externalAges) || HasAgeRows(deathAges);

            private static bool HasAgeRows(List<AgeEntry> rows)
            {
                return rows != null && rows.Exists(row => row != null && row.id >= 0 && row.weeks >= 0);
            }

            public void PrepareForSave(IModSaveContext context)
            {
                if (owner._prepareForSave != null)
                    owner._prepareForSave();
            }

            public void RestoreAfterLoad(IModSaveContext context)
            {
                owner.ImportNativeAges();
                if (owner._restoreAfterLoad != null)
                    owner._restoreAfterLoad();
            }

            public bool ValidateAfterLoad(IModSaveContext context, out string diagnosticMessage)
            {
                if (owner._validateAfterLoad == null || owner._validateAfterLoad())
                {
                    diagnosticMessage = null;
                    return true;
                }

                diagnosticMessage = "AgeTracker did not finish hydrating the restored age container.";
                return false;
            }
        }
    }
}
