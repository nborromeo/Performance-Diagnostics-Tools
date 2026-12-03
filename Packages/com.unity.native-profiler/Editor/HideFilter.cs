using System;
using System.Collections.Generic;

namespace NativeProfiler
{
    internal enum HideMode
    {
        /// <summary>Remove the function from the stacks: its time is charged to its caller.</summary>
        Frame = 0,
        /// <summary>Drop every sample whose stack goes through the function (it and all its callees).</summary>
        Subtree = 1,
    }

    /// <summary>One entry of the hidden list. Persisted as JSON (field names are part of the format).</summary>
    [Serializable]
    internal sealed class HideRule
    {
        public string function;   // empty for whole-module rules
        public string module;
        public bool wholeModule;
        public HideMode mode;
        public bool enabled = true;

        public string Label => wholeModule ? $"Module {module}" : function;

        public bool SameTarget(HideRule other) =>
            wholeModule == other.wholeModule && module == other.module && (wholeModule || function == other.function);
    }

    /// <summary>
    /// Hide rules compiled against one capture: one byte per function id, so applying them to a stack is a single
    /// array lookup per frame. Immutable, no Unity API.
    /// </summary>
    internal sealed class HideFilter
    {
        const byte k_Keep = 0, k_Merge = 1, k_Prune = 2;

        readonly byte[] m_Action;
        readonly int m_AllHiddenId;

        public bool PrunesAnything { get; }

        HideFilter(byte[] action, int allHiddenId, bool prunes)
        {
            m_Action = action;
            m_AllHiddenId = allHiddenId;
            PrunesAnything = prunes;
        }

        /// <summary>Null when no enabled rule matches anything in this capture.</summary>
        public static HideFilter Compile(ProfileData data, IReadOnlyList<HideRule> rules)
        {
            var byFunction = new Dictionary<(string, string), byte>();
            var byModule = new Dictionary<string, byte>(StringComparer.Ordinal);
            foreach (var r in rules)
            {
                if (r == null || !r.enabled)
                    continue;
                var action = r.mode == HideMode.Subtree ? k_Prune : k_Merge;
                if (r.wholeModule)
                    byModule[r.module ?? string.Empty] = Max(byModule.TryGetValue(r.module ?? string.Empty, out var m) ? m : k_Keep, action);
                else
                {
                    var key = (r.function ?? string.Empty, r.module ?? string.Empty);
                    byFunction[key] = Max(byFunction.TryGetValue(key, out var f) ? f : k_Keep, action);
                }
            }
            if (byFunction.Count == 0 && byModule.Count == 0)
                return null;

            // Intern first: the table must cover this id too.
            var allHiddenId = data.InternFunction("[all frames hidden]", null, FunctionKind.Synthetic);
            var table = new byte[data.Functions.Count];
            var any = false;
            var prunes = false;
            for (var i = 0; i < table.Length; i++)
            {
                var fn = data.Functions[i];
                if (fn.Kind == FunctionKind.Synthetic)
                    continue;
                var a = byModule.TryGetValue(fn.Module, out var m) ? m : k_Keep;
                if (byFunction.TryGetValue((fn.Name, fn.Module), out var f))
                    a = Max(a, f);
                table[i] = a;
                any |= a != k_Keep;
                prunes |= a == k_Prune;
            }
            return any ? new HideFilter(table, allHiddenId, prunes) : null;
        }

        static byte Max(byte a, byte b) => a > b ? a : b;

        /// <summary>Applies the rules to a root -> leaf stack in place. Returns false when the sample is dropped.</summary>
        public bool Apply(List<int> stack)
        {
            var write = 0;
            for (var i = 0; i < stack.Count; i++)
            {
                var id = stack[i];
                var a = (uint)id < (uint)m_Action.Length ? m_Action[id] : k_Keep;
                if (a == k_Prune)
                    return false;
                if (a == k_Keep)
                    stack[write++] = id;
            }
            if (write == 0)
            {
                stack.Clear();
                stack.Add(m_AllHiddenId);
                return true;
            }
            stack.RemoveRange(write, stack.Count - write);
            return true;
        }
    }
}
