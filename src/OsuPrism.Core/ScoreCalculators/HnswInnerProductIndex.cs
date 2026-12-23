#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace OsuFinder.App
{
    /// <summary>
    /// High-performance flat-array Inner-Product HNSW index aligned for 128D (16 x 8D AVX2 Vector256 blocks).
    /// Zero heap pointer-chasing on Layer 0, O(1) token-based visited clearing per thread,
    /// heuristic neighbor diversity pruning, and &lt; 0.1s binary mmap/stream serialization.
    /// </summary>
    public sealed class HnswInnerProductIndex
    {
        public const int Dim = 128;

        public int Count { get; }
        public int M { get; }
        public int M0 { get; }
        public int EfConstruction { get; }

        private int entryPoint;
        private int maxLevel;

        private readonly byte[] nodeLevels;          // [Count]
        private readonly int[] layer0Neighbors;      // [Count * M0], flat contiguous array!
        private readonly byte[] layer0Counts;        // [Count]
        private readonly int[][][]? upperNeighbors;  // [nodeId][level - 1][0..M-1] (null for level-0 nodes, ~93.7% null!)
        private readonly byte[][]? upperCounts;      // [nodeId][level - 1]

        private sealed class SearchWorkspace
        {
            public readonly int[] VisitedStamp;
            public int CurrentStamp;
            public readonly PriorityQueue<int, float> Candidates = new(); // min-heap on (-sim) -> pops highest sim first!
            public readonly PriorityQueue<int, float> TopResults = new(); // min-heap on (+sim) -> pops worst in top-ef!

            public SearchWorkspace(int count)
            {
                VisitedStamp = new int[count];
                CurrentStamp = 1;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int NextStamp()
            {
                CurrentStamp++;
                if (CurrentStamp == int.MaxValue)
                {
                    Array.Clear(VisitedStamp, 0, VisitedStamp.Length);
                    CurrentStamp = 1;
                }
                return CurrentStamp;
            }
        }

        private readonly ThreadLocal<SearchWorkspace> workspaces;

        private HnswInnerProductIndex(
            int count,
            int m,
            int m0,
            int efConstruction,
            int entryPoint,
            int maxLevel,
            byte[] nodeLevels,
            int[] layer0Neighbors,
            byte[] layer0Counts,
            int[][][]? upperNeighbors,
            byte[][]? upperCounts)
        {
            Count = count;
            M = m;
            M0 = m0;
            EfConstruction = efConstruction;
            this.entryPoint = entryPoint;
            this.maxLevel = maxLevel;
            this.nodeLevels = nodeLevels;
            this.layer0Neighbors = layer0Neighbors;
            this.layer0Counts = layer0Counts;
            this.upperNeighbors = upperNeighbors;
            this.upperCounts = upperCounts;
            workspaces = new ThreadLocal<SearchWorkspace>(() => new SearchWorkspace(count));
        }

        /// <summary>
        /// 4-way accumulator-unrolled AVX2 128D dot product (~2-3 ns per 128D evaluation).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe float Dot128(float* a, float* b)
        {
            if (Vector256.IsHardwareAccelerated)
            {
                Vector256<float> acc0 = Vector256.Load(a) * Vector256.Load(b);
                Vector256<float> acc1 = Vector256.Load(a + 8) * Vector256.Load(b + 8);
                Vector256<float> acc2 = Vector256.Load(a + 16) * Vector256.Load(b + 16);
                Vector256<float> acc3 = Vector256.Load(a + 24) * Vector256.Load(b + 24);

                acc0 += Vector256.Load(a + 32) * Vector256.Load(b + 32);
                acc1 += Vector256.Load(a + 40) * Vector256.Load(b + 40);
                acc2 += Vector256.Load(a + 48) * Vector256.Load(b + 48);
                acc3 += Vector256.Load(a + 56) * Vector256.Load(b + 56);

                acc0 += Vector256.Load(a + 64) * Vector256.Load(b + 64);
                acc1 += Vector256.Load(a + 72) * Vector256.Load(b + 72);
                acc2 += Vector256.Load(a + 80) * Vector256.Load(b + 80);
                acc3 += Vector256.Load(a + 88) * Vector256.Load(b + 88);

                acc0 += Vector256.Load(a + 96) * Vector256.Load(b + 96);
                acc1 += Vector256.Load(a + 104) * Vector256.Load(b + 104);
                acc2 += Vector256.Load(a + 112) * Vector256.Load(b + 112);
                acc3 += Vector256.Load(a + 120) * Vector256.Load(b + 120);

                return Vector256.Sum((acc0 + acc1) + (acc2 + acc3));
            }

            float sum = 0f;
            for (int i = 0; i < Dim; i++)
                sum += a[i] * b[i];
            return sum;
        }

        /// <summary>
        /// Computes all 16 per-skillset 8D cosine similarities in 16 single-register AVX2 products.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe void ComputeSubspaceCosines16(float* unitQuery128, float* target128, Span<float> cosines16Out)
        {
            for (int k = 0; k < 16; k++)
            {
                int off = k * 8;
                if (Vector256.IsHardwareAccelerated)
                {
                    cosines16Out[k] = Vector256.Sum(Vector256.Load(unitQuery128 + off) * Vector256.Load(target128 + off));
                }
                else
                {
                    float s = 0f;
                    for (int j = 0; j < 8; j++)
                        s += unitQuery128[off + j] * target128[off + j];
                    cosines16Out[k] = s;
                }
            }
        }

        public static unsafe HnswInnerProductIndex BuildParallel(
            float[] embeddingsFlat,
            int count,
            int m = 16,
            int efConstruction = 72,
            int? threads = null,
            Action<string>? logger = null)
        {
            if (embeddingsFlat.Length < (long)count * Dim)
                throw new ArgumentException("Embeddings buffer is smaller than count * 128.");

            int m0 = m * 2;
            double mult = 1.0 / Math.Log(m);

            var rng = new Random(42);
            byte[] levels = new byte[count];
            var upperN = new int[count][][];
            var upperC = new byte[count][];

            int initialMaxLevel = 0;
            int initialEntry = 0;

            for (int i = 0; i < count; i++)
            {
                double u = Math.Max(1e-12, rng.NextDouble());
                int lvl = Math.Min(12, (int)(-Math.Log(u) * mult));
                levels[i] = (byte)lvl;
                if (lvl > 0)
                {
                    upperN[i] = new int[lvl][];
                    upperC[i] = new byte[lvl];
                    for (int l = 0; l < lvl; l++)
                        upperN[i][l] = new int[m];
                }
                if (lvl > initialMaxLevel)
                {
                    initialMaxLevel = lvl;
                    initialEntry = i;
                }
            }

            // Shuffled insertion order so consecutive mod variants of the same beatmap don't cluster early hubs.
            int[] order = new int[count];
            int pos = 0;
            order[pos++] = initialEntry;
            for (int i = 0; i < count; i++)
            {
                if (i != initialEntry)
                    order[pos++] = i;
            }
            for (int i = count - 1; i > 1; i--)
            {
                int j = 1 + rng.Next(i);
                (order[i], order[j]) = (order[j], order[i]);
            }

            var index = new HnswInnerProductIndex(
                count, m, m0, efConstruction,
                entryPoint: initialEntry,
                maxLevel: levels[initialEntry],
                nodeLevels: levels,
                layer0Neighbors: new int[count * m0],
                layer0Counts: new byte[count],
                upperNeighbors: upperN,
                upperCounts: upperC);

            const int LockMask = 65535;
            object[] stripedLocks = new object[LockMask + 1];
            for (int i = 0; i <= LockMask; i++)
                stripedLocks[i] = new object();
            object entryLock = new object();

            int degParallel = threads ?? Environment.ProcessorCount;
            var sw = Stopwatch.StartNew();
            int inserted = 1;

            GCHandle pin = GCHandle.Alloc(embeddingsFlat, GCHandleType.Pinned);
            try
            {
                float* basePtr = (float*)pin.AddrOfPinnedObject();

                Parallel.For(
                    1,
                    count,
                    new ParallelOptions { MaxDegreeOfParallelism = degParallel },
                    idx =>
                    {
                        int u = order[idx];
                        int uLevel = levels[u];
                        float* uVec = basePtr + (long)u * Dim;
                        var ws = index.workspaces.Value!;

                        int currObj = Volatile.Read(ref index.entryPoint);
                        int topL = Volatile.Read(ref index.maxLevel);
                        float currSim = Dot128(uVec, basePtr + (long)currObj * Dim);

                        // 1. Greedy descent down upper layers above uLevel
                        for (int lc = topL; lc > uLevel; lc--)
                        {
                            bool changed = true;
                            while (changed)
                            {
                                changed = false;
                                lock (stripedLocks[currObj & LockMask])
                                {
                                    if (levels[currObj] >= lc)
                                    {
                                        int cCnt = upperC[currObj][lc - 1];
                                        int[] cArr = upperN[currObj][lc - 1];
                                        for (int k = 0; k < cCnt; k++)
                                        {
                                            int nb = cArr[k];
                                            float s = Dot128(uVec, basePtr + (long)nb * Dim);
                                            if (s > currSim)
                                            {
                                                currSim = s;
                                                currObj = nb;
                                                changed = true;
                                            }
                                        }
                                    }
                                }
                            }
                        }

                        // 2. Beam search & bidirectional heuristic linking at layers min(uLevel, topL) .. 0
                        Span<(int Id, float Sim)> selected = stackalloc (int, float)[m0];
                        Span<(int Id, float Sim)> pool = stackalloc (int, float)[efConstruction + m0 + 4];

                        for (int lc = Math.Min(uLevel, topL); lc >= 0; lc--)
                        {
                            int maxDeg = lc == 0 ? m0 : m;
                            int poolCount = index.searchLayerForBuild(
                                basePtr, uVec, currObj, efConstruction, lc, ws, stripedLocks, pool);

                            int selCount = selectNeighborsHeuristic(basePtr, pool.Slice(0, poolCount), maxDeg, selected);
                            if (selCount > 0)
                                currObj = selected[0].Id;

                            // Write u's outgoing edges
                            lock (stripedLocks[u & LockMask])
                            {
                                if (lc == 0)
                                {
                                    int baseOff = u * m0;
                                    for (int k = 0; k < selCount; k++)
                                        index.layer0Neighbors[baseOff + k] = selected[k].Id;
                                    index.layer0Counts[u] = (byte)selCount;
                                }
                                else
                                {
                                    int[] dst = upperN[u][lc - 1];
                                    for (int k = 0; k < selCount; k++)
                                        dst[k] = selected[k].Id;
                                    upperC[u][lc - 1] = (byte)selCount;
                                }
                            }

                            // Add reverse edges nb -> u (pruning with heuristic if degree exceeds maxDeg)
                            for (int k = 0; k < selCount; k++)
                            {
                                int nb = selected[k].Id;
                                float nbSimToU = selected[k].Sim;
                                index.connectReverseEdge(basePtr, nb, u, nbSimToU, lc, maxDeg, stripedLocks);
                            }
                        }

                        if (uLevel > Volatile.Read(ref index.maxLevel))
                        {
                            lock (entryLock)
                            {
                                if (uLevel > index.maxLevel)
                                {
                                    index.entryPoint = u;
                                    Volatile.Write(ref index.maxLevel, uLevel);
                                }
                            }
                        }

                        int done = Interlocked.Increment(ref inserted);
                        if (logger != null && (done % 100_000 == 0 || done == count))
                        {
                            double sec = Math.Max(0.001, sw.Elapsed.TotalSeconds);
                            logger($"  [HNSW {done,7:N0}/{count:N0}] {done / sec:N0} vecs/s | elapsed {sec:0.0}s");
                        }
                    });
            }
            finally
            {
                pin.Free();
            }

            return index;
        }

        private unsafe int searchLayerForBuild(
            float* basePtr,
            float* qVec,
            int enterNode,
            int ef,
            int level,
            SearchWorkspace ws,
            object[] stripedLocks,
            Span<(int Id, float Sim)> outSortedDesc)
        {
            const int LockMask = 65535;
            int stamp = ws.NextStamp();
            int[] visited = ws.VisitedStamp;

            ws.Candidates.Clear();
            ws.TopResults.Clear();

            visited[enterNode] = stamp;
            float enterSim = Dot128(qVec, basePtr + (long)enterNode * Dim);
            ws.Candidates.Enqueue(enterNode, -enterSim);
            ws.TopResults.Enqueue(enterNode, enterSim);
            float lowerBound = enterSim;

            Span<int> localNbs = stackalloc int[M0];

            while (ws.Candidates.TryDequeue(out int curr, out float negSim))
            {
                float currSim = -negSim;
                if (currSim < lowerBound && ws.TopResults.Count >= ef)
                    break;

                int deg = 0;
                lock (stripedLocks[curr & LockMask])
                {
                    if (level == 0)
                    {
                        deg = layer0Counts[curr];
                        int off = curr * M0;
                        for (int i = 0; i < deg; i++)
                            localNbs[i] = layer0Neighbors[off + i];
                    }
                    else if (nodeLevels[curr] >= level)
                    {
                        deg = upperCounts![curr][level - 1];
                        int[] arr = upperNeighbors![curr][level - 1];
                        for (int i = 0; i < deg; i++)
                            localNbs[i] = arr[i];
                    }
                }

                for (int i = 0; i < deg; i++)
                {
                    int nb = localNbs[i];
                    if (visited[nb] == stamp)
                        continue;
                    visited[nb] = stamp;

                    float sim = Dot128(qVec, basePtr + (long)nb * Dim);
                    if (ws.TopResults.Count < ef || sim > lowerBound)
                    {
                        ws.Candidates.Enqueue(nb, -sim);
                        ws.TopResults.Enqueue(nb, sim);
                        if (ws.TopResults.Count > ef)
                            ws.TopResults.Dequeue();
                        ws.TopResults.TryPeek(out _, out lowerBound);
                    }
                }
            }

            int n = Math.Min(ws.TopResults.Count, outSortedDesc.Length);
            // Pop ascending -> place from back so outSortedDesc[0] is highest similarity!
            while (ws.TopResults.Count > n)
                ws.TopResults.Dequeue();
            for (int i = n - 1; i >= 0; i--)
            {
                ws.TopResults.TryDequeue(out int id, out float sim);
                outSortedDesc[i] = (id, sim);
            }
            return n;
        }

        private static unsafe int selectNeighborsHeuristic(
            float* basePtr,
            ReadOnlySpan<(int Id, float Sim)> candidatesDesc,
            int maxM,
            Span<(int Id, float Sim)> selectedOut)
        {
            if (candidatesDesc.Length <= maxM)
            {
                candidatesDesc.CopyTo(selectedOut);
                return candidatesDesc.Length;
            }

            int selCount = 0;
            Span<int> overflow = stackalloc int[candidatesDesc.Length];
            int ovCount = 0;

            for (int i = 0; i < candidatesDesc.Length && selCount < maxM; i++)
            {
                var cand = candidatesDesc[i];
                float* cVec = basePtr + (long)cand.Id * Dim;
                bool good = true;

                // Keep cand if it is closer (higher dot product) to target u than to any already-selected neighbor!
                // Note: since ||u||^2 = ||nb||^2 = 16, inner product comparison is exact cosine/Euclidean comparison!
                for (int j = 0; j < selCount; j++)
                {
                    float simToSelected = Dot128(cVec, basePtr + (long)selectedOut[j].Id * Dim);
                    if (simToSelected > cand.Sim)
                    {
                        good = false;
                        break;
                    }
                }

                if (good)
                    selectedOut[selCount++] = cand;
                else
                    overflow[ovCount++] = i;
            }

            for (int i = 0; i < ovCount && selCount < maxM; i++)
                selectedOut[selCount++] = candidatesDesc[overflow[i]];

            return selCount;
        }

        private unsafe void connectReverseEdge(
            float* basePtr,
            int nb,
            int u,
            float simNbToU,
            int level,
            int maxDeg,
            object[] stripedLocks)
        {
            const int LockMask = 65535;
            lock (stripedLocks[nb & LockMask])
            {
                if (level > nodeLevels[nb])
                    return;

                if (level == 0)
                {
                    int cnt = layer0Counts[nb];
                    int off = nb * M0;
                    for (int i = 0; i < cnt; i++)
                    {
                        if (layer0Neighbors[off + i] == u)
                            return;
                    }

                    if (cnt < maxDeg)
                    {
                        layer0Neighbors[off + cnt] = u;
                        layer0Counts[nb] = (byte)(cnt + 1);
                        return;
                    }

                    Span<(int Id, float Sim)> cand = stackalloc (int, float)[maxDeg + 1];
                    float* nbVec = basePtr + (long)nb * Dim;
                    for (int i = 0; i < maxDeg; i++)
                    {
                        int id = layer0Neighbors[off + i];
                        cand[i] = (id, Dot128(nbVec, basePtr + (long)id * Dim));
                    }
                    cand[maxDeg] = (u, simNbToU);
                    sortDesc(cand);

                    Span<(int Id, float Sim)> pruned = stackalloc (int, float)[maxDeg];
                    int newCnt = selectNeighborsHeuristic(basePtr, cand, maxDeg, pruned);
                    for (int i = 0; i < newCnt; i++)
                        layer0Neighbors[off + i] = pruned[i].Id;
                    layer0Counts[nb] = (byte)newCnt;
                }
                else
                {
                    int cnt = upperCounts![nb][level - 1];
                    int[] arr = upperNeighbors![nb][level - 1];
                    for (int i = 0; i < cnt; i++)
                    {
                        if (arr[i] == u)
                            return;
                    }

                    if (cnt < maxDeg)
                    {
                        arr[cnt] = u;
                        upperCounts[nb][level - 1] = (byte)(cnt + 1);
                        return;
                    }

                    Span<(int Id, float Sim)> cand = stackalloc (int, float)[maxDeg + 1];
                    float* nbVec = basePtr + (long)nb * Dim;
                    for (int i = 0; i < maxDeg; i++)
                    {
                        int id = arr[i];
                        cand[i] = (id, Dot128(nbVec, basePtr + (long)id * Dim));
                    }
                    cand[maxDeg] = (u, simNbToU);
                    sortDesc(cand);

                    Span<(int Id, float Sim)> pruned = stackalloc (int, float)[maxDeg];
                    int newCnt = selectNeighborsHeuristic(basePtr, cand, maxDeg, pruned);
                    for (int i = 0; i < newCnt; i++)
                        arr[i] = pruned[i].Id;
                    upperCounts[nb][level - 1] = (byte)newCnt;
                }
            }
        }

        private static void sortDesc(Span<(int Id, float Sim)> span)
        {
            for (int i = 1; i < span.Length; i++)
            {
                var key = span[i];
                int j = i - 1;
                while (j >= 0 && span[j].Sim < key.Sim)
                {
                    span[j + 1] = span[j];
                    j--;
                }
                span[j + 1] = key;
            }
        }

        /// <summary>
        /// Lock-free read-only Inner-Product HNSW beam search with optional inline row predicate.
        /// Returns results sorted by descending inner product.
        /// </summary>
        public unsafe List<(int VariantIdx, float InnerProduct)> Search(
            float* basePtr,
            ReadOnlySpan<float> weightedQuery128,
            int topK,
            int efSearch = 160,
            Func<int, bool>? filterPredicate = null)
        {
            int ef = Math.Max(efSearch, topK);
            var ws = workspaces.Value!;
            int stamp = ws.NextStamp();
            int[] visited = ws.VisitedStamp;

            fixed (float* qPtr = weightedQuery128)
            {
                int currObj = entryPoint;
                float currSim = Dot128(qPtr, basePtr + (long)currObj * Dim);

                for (int lc = maxLevel; lc > 0; lc--)
                {
                    bool changed = true;
                    while (changed)
                    {
                        changed = false;
                        if (nodeLevels[currObj] >= lc)
                        {
                            int cCnt = upperCounts![currObj][lc - 1];
                            int[] cArr = upperNeighbors![currObj][lc - 1];
                            for (int k = 0; k < cCnt; k++)
                            {
                                int nb = cArr[k];
                                float s = Dot128(qPtr, basePtr + (long)nb * Dim);
                                if (s > currSim)
                                {
                                    currSim = s;
                                    currObj = nb;
                                    changed = true;
                                }
                            }
                        }
                    }
                }

                ws.Candidates.Clear();
                ws.TopResults.Clear();

                // Dual-beam filtered HNSW:
                // - When unfiltered, TopResults (size ef) serves as both the navigation beam and result heap.
                // - When filtered, TopResults bounds graph navigation (size ef) so search never degenerates into blind BFS
                //   when the query vector starts outside the filter predicate, while a separate filteredHeap collects topK matches!
                if (filterPredicate == null)
                {
                    visited[currObj] = stamp;
                    ws.Candidates.Enqueue(currObj, -currSim);
                    ws.TopResults.Enqueue(currObj, currSim);
                    float lowerBound = currSim;

                    while (ws.Candidates.TryDequeue(out int curr, out float negSim))
                    {
                        float cSim = -negSim;
                        if (cSim < lowerBound && ws.TopResults.Count >= ef)
                            break;

                        int deg = layer0Counts[curr];
                        int off = curr * M0;

                        for (int i = 0; i < deg; i++)
                        {
                            int nb = layer0Neighbors[off + i];
                            if (visited[nb] == stamp)
                                continue;
                            visited[nb] = stamp;

                            float sim = Dot128(qPtr, basePtr + (long)nb * Dim);
                            if (ws.TopResults.Count < ef || sim > lowerBound)
                            {
                                ws.Candidates.Enqueue(nb, -sim);
                                ws.TopResults.Enqueue(nb, sim);
                                if (ws.TopResults.Count > ef)
                                    ws.TopResults.Dequeue();
                                if (ws.TopResults.Count >= ef)
                                    ws.TopResults.TryPeek(out _, out lowerBound);
                            }
                        }
                    }

                    while (ws.TopResults.Count > topK)
                        ws.TopResults.Dequeue();

                    int resCount = ws.TopResults.Count;
                    var list = new List<(int, float)>(resCount);
                    for (int i = 0; i < resCount; i++)
                    {
                        ws.TopResults.TryDequeue(out int id, out float sim);
                        list.Add((id, sim));
                    }
                    list.Reverse();
                    return list;
                }
                else
                {
                    int navEf = Math.Max(ef, 220);
                    var filteredHeap = new PriorityQueue<int, float>(topK + 2);
                    float filteredBound = float.NegativeInfinity;

                    visited[currObj] = stamp;
                    ws.Candidates.Enqueue(currObj, -currSim);
                    ws.TopResults.Enqueue(currObj, currSim);
                    float navBound = currSim;

                    if (filterPredicate(currObj))
                    {
                        filteredHeap.Enqueue(currObj, currSim);
                        if (filteredHeap.Count >= topK)
                            filteredHeap.TryPeek(out _, out filteredBound);
                    }

                    int explored = 0;
                    int maxExplore = Math.Max(navEf * 16, 4096);

                    while (ws.Candidates.TryDequeue(out int curr, out float negSim))
                    {
                        float cSim = -negSim;
                        if (cSim < navBound && ws.TopResults.Count >= navEf && filteredHeap.Count >= topK)
                            break;
                        if (++explored > maxExplore)
                            break;

                        int deg = layer0Counts[curr];
                        int off = curr * M0;

                        for (int i = 0; i < deg; i++)
                        {
                            int nb = layer0Neighbors[off + i];
                            if (visited[nb] == stamp)
                                continue;
                            visited[nb] = stamp;

                            float sim = Dot128(qPtr, basePtr + (long)nb * Dim);
                            bool enterNav = ws.TopResults.Count < navEf || sim > navBound || (filteredHeap.Count < topK && explored < maxExplore / 2);
                            if (enterNav)
                            {
                                ws.Candidates.Enqueue(nb, -sim);
                                ws.TopResults.Enqueue(nb, sim);
                                if (ws.TopResults.Count > navEf)
                                    ws.TopResults.Dequeue();
                                if (ws.TopResults.Count >= navEf)
                                    ws.TopResults.TryPeek(out _, out navBound);
                            }

                            if ((filteredHeap.Count < topK || sim > filteredBound) && filterPredicate(nb))
                            {
                                if (filteredHeap.Count < topK)
                                {
                                    filteredHeap.Enqueue(nb, sim);
                                    if (filteredHeap.Count == topK)
                                        filteredHeap.TryPeek(out _, out filteredBound);
                                }
                                else if (sim > filteredBound)
                                {
                                    filteredHeap.EnqueueDequeue(nb, sim);
                                    filteredHeap.TryPeek(out _, out filteredBound);
                                }
                            }
                        }
                    }

                    int resCount = filteredHeap.Count;
                    var list = new List<(int, float)>(resCount);
                    for (int i = 0; i < resCount; i++)
                    {
                        filteredHeap.TryDequeue(out int id, out float sim);
                        list.Add((id, sim));
                    }
                    list.Reverse();
                    return list;
                }
            }
        }

        public void Save(string path)
        {
            using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024);
            using var bw = new BinaryWriter(fs, Encoding.ASCII, leaveOpen: false);

            bw.Write(Encoding.ASCII.GetBytes("OSUFHNSW"));
            bw.Write(1u);
            bw.Write(Count);
            bw.Write(M);
            bw.Write(M0);
            bw.Write(EfConstruction);
            bw.Write(entryPoint);
            bw.Write(maxLevel);

            bw.Write(nodeLevels);
            bw.Write(layer0Counts);
            bw.Write(MemoryMarshal.AsBytes(layer0Neighbors.AsSpan()));

            int upperNodeCount = 0;
            for (int i = 0; i < Count; i++)
            {
                if (nodeLevels[i] > 0)
                    upperNodeCount++;
            }
            bw.Write(upperNodeCount);

            for (int i = 0; i < Count; i++)
            {
                int lvl = nodeLevels[i];
                if (lvl == 0)
                    continue;

                bw.Write(i);
                bw.Write(upperCounts![i]);
                for (int l = 0; l < lvl; l++)
                    bw.Write(MemoryMarshal.AsBytes(upperNeighbors![i][l].AsSpan(0, upperCounts[i][l])));
            }
        }

        public static HnswInnerProductIndex Load(string path)
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024);
            using var br = new BinaryReader(fs, Encoding.ASCII, leaveOpen: false);

            string magic = Encoding.ASCII.GetString(br.ReadBytes(8));
            if (magic != "OSUFHNSW")
                throw new InvalidDataException($"Invalid HNSW file magic: {magic}");

            uint ver = br.ReadUInt32();
            if (ver != 1)
                throw new InvalidDataException($"Unsupported HNSW version: {ver}");

            int count = br.ReadInt32();
            int m = br.ReadInt32();
            int m0 = br.ReadInt32();
            int efC = br.ReadInt32();
            int entry = br.ReadInt32();
            int maxL = br.ReadInt32();

            byte[] levels = br.ReadBytes(count);
            byte[] l0Counts = br.ReadBytes(count);

            int[] l0Neighbors = new int[count * m0];
            int totalBytes = l0Neighbors.Length * sizeof(int);
            Span<byte> l0Bytes = MemoryMarshal.AsBytes(l0Neighbors.AsSpan());
            int read = 0;
            while (read < totalBytes)
            {
                int got = fs.Read(l0Bytes.Slice(read));
                if (got <= 0) throw new EndOfStreamException();
                read += got;
            }

            int upperNodeCount = br.ReadInt32();
            var upperN = new int[count][][];
            var upperC = new byte[count][];

            for (int u = 0; u < upperNodeCount; u++)
            {
                int nodeId = br.ReadInt32();
                int lvl = levels[nodeId];
                byte[] cnts = br.ReadBytes(lvl);
                upperC[nodeId] = cnts;
                upperN[nodeId] = new int[lvl][];

                for (int l = 0; l < lvl; l++)
                {
                    int[] arr = new int[m];
                    int c = cnts[l];
                    if (c > 0)
                    {
                        Span<byte> dst = MemoryMarshal.AsBytes(arr.AsSpan(0, c));
                        int r = 0;
                        while (r < dst.Length)
                        {
                            int g = fs.Read(dst.Slice(r));
                            if (g <= 0) throw new EndOfStreamException();
                            r += g;
                        }
                    }
                    upperN[nodeId][l] = arr;
                }
            }

            return new HnswInnerProductIndex(
                count, m, m0, efC, entry, maxL,
                levels, l0Neighbors, l0Counts, upperN, upperC);
        }
    }
}
