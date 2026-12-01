using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using DV;
using DV.Logic.Job;
using DV.ThingTypes;
using HarmonyLib;
using UnityEngine;

namespace CircleHauls.Jobs
{
    /// <summary>
    /// Ingame-Uhr der Mod: zählt vergangene Ingame-Sekunden (Tageslänge aus den Spieleinstellungen, Schlafen/Zeitsprung inklusive).
    /// Monoton – unabhängig davon, ob das Spiel Datum/Tag weiterzählt.
    /// </summary>
    internal static class GameClock
    {
        public static double Now { get; private set; }

        /// <summary>Jeden Frame aus UMM (echte, skalierte Delta-Zeit). Pausiert → keine Zeit.</summary>
        public static void Tick(float dt)
        {
            if (dt <= 0f || !TimeUtil.IsFlowing) return;
            float dayMinutes = Globals.G?.GameParams != null ? Globals.G.GameParams.DayLengthInMinutes : 0f;
            if (dayMinutes <= 0f) return;
            Now += dt * (1440.0 / dayMinutes); // Ingame-Sekunden pro echter Sekunde
        }

        /// <summary>Schlafen / Zeit vorspulen: Betrag in Ingame-Sekunden.</summary>
        [HarmonyPatch(typeof(TimeAdvance), nameof(TimeAdvance.AdvanceTime))]
        private static class AdvancePatch
        {
            private static void Postfix(float amountOfTimeToSkipInSeconds)
            {
                if (amountOfTimeToSkipInSeconds > 0f) Now += amountOfTimeToSkipInSeconds;
            }
        }

        // ---------------------------------------------------------------- Uhrzeit (nur für die Anzeige)

        private static bool _todTried;
        private static PropertyInfo _todInstance;
        private static FieldInfo _todCycle, _todHour;

        /// <summary>Aktuelle Ingame-Uhrzeit in Stunden (0–24), null wenn nicht lesbar. TOD_Sky liegt in einer anderen Assembly → Reflection.</summary>
        public static float? HourOfDay()
        {
            try
            {
                if (!_todTried)
                {
                    _todTried = true;
                    Type tod = null;
                    foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        tod = asm.GetType("TOD_Sky", false); // gezielt, ohne alle Typen aufzuzählen (kein Log-Spam)
                        if (tod != null) break;
                    }
                    _todInstance = tod?.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static);
                    _todCycle = tod?.GetField("Cycle", BindingFlags.Public | BindingFlags.Instance);
                    _todHour = _todCycle?.FieldType.GetField("Hour", BindingFlags.Public | BindingFlags.Instance);
                }
                var sky = _todInstance?.GetValue(null);
                var cycle = sky != null ? _todCycle?.GetValue(sky) : null;
                var hour = cycle != null ? _todHour?.GetValue(cycle) : null;
                switch (hour)
                {
                    case OverridableValue<float> ov: return ov.CurrentValue;
                    case float f: return f;
                    default: return null;
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        public static string FormatHour(float hour)
        {
            hour = ((hour % 24f) + 24f) % 24f;
            int total = Mathf.FloorToInt(hour * 60f);
            return $"{total / 60:00}:{total % 60:00}";
        }
    }

    /// <summary>
    /// Zugumlauf-Angebote verfallen nach x Ingame-Stunden. Nicht angenommene Angebote werden dann wieder
    /// der ursprüngliche Vanilla-Auftrag mit denselben Wagen (vorher gespeicherte Kette).
    /// </summary>
    internal static class OfferExpiry
    {
        private static float _checkTimer;

        /// <summary>Beim Umwandeln: ursprüngliche Kette merken (ab dem Auftrag, der ersetzt wird).</summary>
        public static JobChainSaveData Capture(IEnumerable<StaticJobDefinition> defs, List<Car> cars)
        {
            try
            {
                var list = defs.Where(d => d != null).ToList();
                if (list.Count == 0 || cars == null || cars.Count == 0) return null;
                var data = list.Select(d => d.GetJobDefinitionSaveData()).ToArray();
                if (data.Any(d => d == null)) return null;
                return new JobChainSaveData(data, cars.Select(c => c.carGuid).ToArray(), false, null, null);
            }
            catch (Exception ex)
            {
                CircleHaulsMain.Warning("Ursprüngliche Kette nicht speicherbar – Angebot verfällt nicht: " + ex.Message);
                return null;
            }
        }

        /// <summary>Laufzeit starten (neues Angebot).</summary>
        public static void Start(CircleHaulJobDefinition def, JobChainSaveData original)
        {
            def.OriginalChain = original;
            float hours = Mathf.Max(1, CircleHaulsMain.Settings.OfferExpiryHours);
            if (original == null || !CircleHaulsMain.Settings.OfferExpiry) { def.OfferExpiresAt = 0; def.OfferUntilHour = -1f; return; }
            def.OfferExpiresAt = GameClock.Now + hours * 3600.0;
            var now = GameClock.HourOfDay();
            def.OfferUntilHour = now.HasValue ? (now.Value + hours) % 24f : -1f;
        }

        /// <summary>Alle paar Sekunden: abgelaufene, nicht angenommene Angebote zurückverwandeln (nur Host / Einzelspieler).</summary>
        public static void Tick(float dt)
        {
            _checkTimer += dt;
            if (_checkTimer < 2f) return;
            _checkTimer = 0f;

            var s = CircleHaulsMain.Settings;
            if (s == null || !s.OfferExpiry || !Multiplayer.MpCompat.IsAuthority) return;

            foreach (var def in CircleHaulJobDefinition.ByJobId.Values.Distinct().ToList())
            {
                if (def == null || def.job == null || def.OfferExpiresAt <= 0) continue;
                if (def.job.State != JobState.Available || GameClock.Now < def.OfferExpiresAt) continue;
                Revert(def);
            }
        }

        private static void Revert(CircleHaulJobDefinition def)
        {
            var job = def.job;
            var original = def.OriginalChain;
            def.OfferExpiresAt = 0; // nur einmal versuchen
            var chain = ChainRegistry.FindByDefinition(def);
            if (original == null || chain == null)
            {
                CircleHaulsMain.Warning($"Angebot {job.ID} abgelaufen, aber nicht zurückwandelbar – bleibt bestehen");
                return;
            }

            try
            {
                // Die Wagen gehören gleich wieder dem Vanilla-Auftrag → NICHT mit der alten Kette löschen lassen
                chain.carsForJobChain = new List<Car>();

                string id = job.ID;
                job.ExpireJob();                              // wie Vanilla: Angebot vom Bahnhof/Brett nehmen
                if (chain.jobChainGO != null) chain.DestroyChain();

                var go = JobSaveManager.Instance.LoadJobChain(original, null);
                CircleHaulsMain.Log(go != null
                    ? $"Angebot {id} abgelaufen → wieder Vanilla-Auftrag ({go.name})"
                    : $"Angebot {id} abgelaufen – Vanilla-Auftrag konnte nicht wiederhergestellt werden");
            }
            catch (Exception ex)
            {
                CircleHaulsMain.Error($"Zurückwandeln von {job?.ID} fehlgeschlagen", ex);
            }
        }
    }
}
