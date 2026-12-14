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

                    // Validate before deserialization so a missing id or weeks cannot become zero.
                    foreach (string name in new[] { "ages", "externalAges", "deathAges", "deathDays" })
                    {
                        var rows = ages.GetArray(name);
                        if (rows == null) continue;
                        for (int i = rows.Items.Count - 1; i >= 0; i--)
                        {
                            var row = rows.Items[i].ObjectValue;
                            if (row == null || row.GetInt("id", -1) < 0 || row.GetInt("weeks", -1) < 0)
                                rows.Items.RemoveAt(i);
                        }
                    }

                    // SMM 2.0 keeps its RegisterModData reader internal. Use the same
                    // field and dictionary formats, and commit only a complete decode.
                    var reader = typeof(IModPersistenceLifecycle).Assembly
                        .GetType("ModAPI.Persistence.PersistenceFieldGraphSerializer")
                        ?.GetMethod("DeserializeOverwrite", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
                    if (reader == null)
                    {
                        _log.Warn("[AgeTracker] SMM persistence reader unavailable for embedded Lifespan data.");
                        return;
                    }
                    var imported = new AgePersistenceContainer(this);
                    imported.CopyFrom(_container);
                    try
                    {
                        reader.Invoke(null, new object[] { ManualJson.Serialize(ManualJsonValue.Object(ages), false), imported });
                    }
                    catch (System.Reflection.TargetInvocationException)
                    {
                        _log.Warn("[AgeTracker] Invalid embedded Lifespan record. Keeping existing slot data.");
                        return;
                    }
                    if (imported.CanWrite)
                    {
                        _container.CopyFrom(imported);
                        _log.Info("[AgeTracker] Imported embedded Lifespan records into the active slot.");
                    }
                    return;
                }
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
