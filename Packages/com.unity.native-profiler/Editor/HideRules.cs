using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace NativeProfiler
{
    /// <summary>
    /// The user's hidden call stack entries, persisted per user (EditorPrefs) so they apply to every capture.
    /// <see cref="Version"/> changes on every edit, so views know when to recompile their <see cref="HideFilter"/>.
    /// </summary>
    internal static class HideRules
    {
        const string k_PrefKey = "NativeProfiler.HideRules";

        [Serializable]
        sealed class Store
        {
            public List<HideRule> rules = new List<HideRule>();
        }

        static List<HideRule> s_Rules;

        public static event Action Changed;
        public static int Version { get; private set; }

        public static IReadOnlyList<HideRule> Rules
        {
            get
            {
                if (s_Rules == null)
                    Load();
                return s_Rules;
            }
        }

        public static int EnabledCount
        {
            get
            {
                var n = 0;
                foreach (var r in Rules)
                    if (r.enabled)
                        n++;
                return n;
            }
        }

        static void Load()
        {
            s_Rules = new List<HideRule>();
            var json = EditorPrefs.GetString(k_PrefKey, null);
            if (string.IsNullOrEmpty(json))
                return;
            try
            {
                var store = JsonUtility.FromJson<Store>(json);
                if (store?.rules != null)
                    s_Rules.AddRange(store.rules);
            }
            catch (ArgumentException)
            {
                // Corrupt pref: start over.
            }
        }

        /// <summary>Call after mutating a rule in place.</summary>
        public static void Save()
        {
            EditorPrefs.SetString(k_PrefKey, JsonUtility.ToJson(new Store { rules = s_Rules ?? new List<HideRule>() }));
            Version++;
            Changed?.Invoke();
        }

        /// <summary>Adds the rule, or updates (and re-enables) an existing one with the same target.</summary>
        public static void Add(HideRule rule)
        {
            if (s_Rules == null)
                Load();
            var existing = s_Rules.Find(r => r.SameTarget(rule));
            if (existing != null)
            {
                existing.mode = rule.mode;
                existing.enabled = true;
            }
            else
                s_Rules.Add(rule);
            Save();
        }

        public static void Remove(HideRule rule)
        {
            if (s_Rules != null && s_Rules.Remove(rule))
                Save();
        }

        public static void SetAllEnabled(bool enabled)
        {
            foreach (var r in Rules)
                r.enabled = enabled;
            Save();
        }

        public static void Clear()
        {
            s_Rules?.Clear();
            Save();
        }
    }
}
