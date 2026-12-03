using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace NativeProfiler
{
    internal sealed class CallNode
    {
        const int k_MapThreshold = 12;

        public int Id;
        public int FunctionId;
        public long TotalNs;
        public long SelfNs;
        public CallNode Parent;
        public List<CallNode> Children;
        // Most nodes have a handful of children: scan the list, only build a map for wide nodes.
        Dictionary<int, CallNode> m_ChildMap;

        public bool HasChildren => Children != null && Children.Count > 0;

        public CallNode GetOrAddChild(int functionId, List<CallNode> registry)
        {
            if (Children == null)
                Children = new List<CallNode>(2);
            else if (m_ChildMap != null)
            {
                if (m_ChildMap.TryGetValue(functionId, out var mapped))
                    return mapped;
            }
            else
            {
                for (var i = 0; i < Children.Count; i++)
                    if (Children[i].FunctionId == functionId)
                        return Children[i];
            }

            var child = new CallNode { Id = registry.Count + 1, FunctionId = functionId, Parent = this };
            registry.Add(child);
            Children.Add(child);
            if (m_ChildMap != null)
                m_ChildMap.Add(functionId, child);
            else if (Children.Count > k_MapThreshold)
            {
                m_ChildMap = new Dictionary<int, CallNode>(Children.Count * 2);
                foreach (var c in Children)
                    m_ChildMap[c.FunctionId] = c;
            }
            return child;
        }

        public void SortRecursive()
        {
            if (Children == null)
                return;
            Children.Sort((a, b) => b.TotalNs.CompareTo(a.TotalNs));
            foreach (var c in Children)
                c.SortRecursive();
        }
    }

    internal struct CallTreeOptions
    {
        public bool Inverted;     // bottom-up: roots are the functions where time is actually spent
        public bool ManagedOnly;  // drop native frames, keeping the native callee right below managed code
        public int Thread;        // -1 = all threads (one root per thread)
        public long MinTimeNs;
        public long MaxTimeNs;    // <= 0 = no upper bound
        public HideFilter Hide;   // null = nothing hidden
    }

    internal sealed class CallTree
    {
        public CallNode Root;
        public readonly List<CallNode> Nodes = new List<CallNode>(); // Nodes[id - 1]
        public long TotalNs;
        public int SampleCount;
        /// <summary>Time of the samples dropped by "hide subtree" rules (in the thread / time range).</summary>
        public long HiddenNs;

        public CallNode Find(int id) => id >= 1 && id <= Nodes.Count ? Nodes[id - 1] : null;

        public static bool PassesFilter(in Sample s, in CallTreeOptions o) =>
            (o.Thread < 0 || s.Thread == o.Thread) && s.TimeNs >= o.MinTimeNs && (o.MaxTimeNs <= 0 || s.TimeNs < o.MaxTimeNs);

        /// <summary>
        /// Builds the tree in two passes so the cost scales with the number of distinct call chains rather than
        /// samples: each raw stack (shared by reference between samples) is turned into a function-id chain once,
        /// identical chains are merged with their summed weight, and only those are inserted into the tree.
        /// </summary>
        public static CallTree Build(ProfileData data, CallTreeOptions options)
        {
            var tree = new CallTree { Root = new CallNode { Id = 0, FunctionId = -1 } };
            var cache = new StackCache(data, options.ManagedOnly, options.Hide);

            // Pass 1: aggregate weight per (chain, thread).
            var groups = new Dictionary<long, (long weight, int count)>();
            foreach (var s in data.Samples)
            {
                if (!PassesFilter(s, options))
                    continue;
                var chain = cache.Get(s);
                if (chain < 0)
                {
                    tree.HiddenNs += s.WeightNs;
                    continue;
                }
                var key = ((long)chain << 20) | (uint)(options.Thread < 0 ? s.Thread & 0xFFFFF : 0);
                groups.TryGetValue(key, out var g);
                groups[key] = (g.weight + s.WeightNs, g.count + 1);
            }

            // Pass 2: insert each distinct chain once.
            var threadRoots = new Dictionary<int, int>();
            var stack = new List<int>(256);
            foreach (var kv in groups)
            {
                var chain = cache.Chains[(int)(kv.Key >> 20)];
                var (weight, count) = kv.Value;
                stack.Clear();
                stack.AddRange(chain);
                if (options.Inverted)
                    stack.Reverse();
                if (options.Thread < 0)
                {
                    var thread = (int)(kv.Key & 0xFFFFF);
                    if (!threadRoots.TryGetValue(thread, out var threadFn))
                        threadRoots[thread] = threadFn = data.InternFunction(data.Threads[thread].Name, "thread", FunctionKind.Synthetic);
                    stack.Insert(0, threadFn);
                }

                tree.TotalNs += weight;
                tree.SampleCount += count;
                var node = tree.Root;
                node.TotalNs += weight;
                // Top-down: time is "self" at the leaf. Bottom-up: at the first real frame (the leaf, now a root).
                var selfIndex = options.Inverted ? (options.Thread < 0 ? 1 : 0) : stack.Count - 1;
                for (var i = 0; i < stack.Count; i++)
                {
                    node = node.GetOrAddChild(stack[i], tree.Nodes);
                    node.TotalNs += weight;
                    if (i == selfIndex)
                        node.SelfNs += weight;
                }
            }

            tree.Root.SortRecursive();
            return tree;
        }

        /// <summary>
        /// Memoizes the processed (stale substitution, hide rules, managed-only) function chain of each raw stack.
        /// Raw stacks are shared int[] instances between samples, so the lookup is by reference; distinct raw stacks
        /// that end up identical (e.g. different instruction pointers in the same functions) share one chain.
        /// </summary>
        sealed class StackCache
        {
            readonly ProfileData m_Data;
            readonly bool m_ManagedOnly;
            readonly HideFilter m_Hide;
            readonly int m_StaleId, m_NativeOnlyId;
            readonly Dictionary<int[], int> m_Fresh = new Dictionary<int[], int>(ReferenceComparer.Instance);
            readonly Dictionary<int[], int> m_Stale = new Dictionary<int[], int>(ReferenceComparer.Instance);
            readonly Dictionary<int[], int> m_ChainIds = new Dictionary<int[], int>(ChainComparer.Instance);
            readonly List<int> m_Scratch = new List<int>(256);
            public readonly List<int[]> Chains = new List<int[]>();

            public StackCache(ProfileData data, bool managedOnly, HideFilter hide)
            {
                m_Data = data;
                m_ManagedOnly = managedOnly;
                m_Hide = hide;
                m_StaleId = Symbolicator.StaleFunctionId(data);
                m_NativeOnlyId = NativeOnlyFunctionId(data);
            }

            /// <summary>Chain id of the sample's stack, or -1 when hidden by a subtree rule.</summary>
            public int Get(in Sample s)
            {
                var memo = s.Stale ? m_Stale : m_Fresh;
                if (memo.TryGetValue(s.Frames, out var id))
                    return id;
                if (!FillStack(m_Data, s, m_ManagedOnly, m_Scratch, m_StaleId, m_NativeOnlyId, m_Hide))
                    id = -1;
                else
                {
                    var chain = m_Scratch.ToArray();
                    if (!m_ChainIds.TryGetValue(chain, out id))
                    {
                        id = Chains.Count;
                        Chains.Add(chain);
                        m_ChainIds.Add(chain, id);
                    }
                }
                memo.Add(s.Frames, id);
                return id;
            }
        }

        sealed class ReferenceComparer : IEqualityComparer<int[]>
        {
            public static readonly ReferenceComparer Instance = new ReferenceComparer();
            public bool Equals(int[] a, int[] b) => ReferenceEquals(a, b);
            public int GetHashCode(int[] a) => RuntimeHelpers.GetHashCode(a);
        }

        sealed class ChainComparer : IEqualityComparer<int[]>
        {
            public static readonly ChainComparer Instance = new ChainComparer();

            public bool Equals(int[] a, int[] b)
            {
                if (a.Length != b.Length)
                    return false;
                for (var i = 0; i < a.Length; i++)
                    if (a[i] != b[i])
                        return false;
                return true;
            }

            public int GetHashCode(int[] a)
            {
                unchecked
                {
                    var h = (uint)a.Length * 2654435761u;
                    foreach (var v in a)
                        h = (h ^ (uint)v) * 16777619u;
                    return (int)h;
                }
            }
        }

        /// <summary>
        /// Fills <paramref name="stack"/> with the sample's function ids, root -> leaf, with hide rules and the
        /// managed-only filter applied. Returns false when a "hide subtree" rule drops the sample.
        /// </summary>
        public static bool FillStack(ProfileData data, in Sample s, bool managedOnly, List<int> stack, int staleId, int nativeOnlyId, HideFilter hide)
        {
            stack.Clear();
            for (var i = s.Frames.Length - 1; i >= 0; i--)
            {
                var f = data.Frames[s.Frames[i]];
                stack.Add(s.Stale && f.IsJitCandidate ? staleId : f.FunctionId);
            }
            if (hide != null && !hide.Apply(stack))
                return false;
            if (managedOnly)
                KeepManaged(data, stack, nativeOnlyId);
            return true;
        }

        public static int NativeOnlyFunctionId(ProfileData data) =>
            data.InternFunction("[native only — no managed frames]", null, FunctionKind.Synthetic);

        /// <summary>
        /// Keeps only managed frames plus the first native frame called from managed code
        /// (usually the icall / engine binding where the time actually goes).
        /// </summary>
        static void KeepManaged(ProfileData data, List<int> stack, int nativeOnlyId)
        {
            var lastManaged = -1;
            for (var i = stack.Count - 1; i >= 0; i--)
            {
                if (data.Functions[stack[i]].Kind == FunctionKind.Managed)
                {
                    lastManaged = i;
                    break;
                }
            }
            if (lastManaged < 0)
            {
                var leaf = stack.Count > 0 ? stack[stack.Count - 1] : nativeOnlyId;
                stack.Clear();
                stack.Add(nativeOnlyId);
                stack.Add(leaf);
                return;
            }

            var write = 0;
            for (var i = 0; i < stack.Count; i++)
            {
                var keep = data.Functions[stack[i]].Kind == FunctionKind.Managed || i == lastManaged + 1;
                if (keep)
                    stack[write++] = stack[i];
            }
            stack.RemoveRange(write, stack.Count - write);
        }
    }
}
