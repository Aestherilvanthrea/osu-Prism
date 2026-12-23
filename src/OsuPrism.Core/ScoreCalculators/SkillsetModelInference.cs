#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace OsuFinder.App
{
    public sealed class SkillsetPrediction
    {
        /// <summary>128D embedding composed of 16 separately unit-normalized 8D skillset blocks (||Embedding||_2 == 4.0).</summary>
        public float[] Embedding128 { get; init; } = Array.Empty<float>();

        /// <summary>18 skillset prominence scores in [0, 100]: 0..15 core skillsets, 16 = HD reading, 17 = Flashlight.</summary>
        public float[] SkillScores18 { get; init; } = Array.Empty<float>();

        /// <summary>Multi-label bitmask: bits 0..15 for core skillsets >= threshold (at least top-1 bit set), bit 16 for Flashlight.</summary>
        public uint SkillsetMask { get; init; }

        public IReadOnlyList<string> GetActiveSkillsetKeys(bool includeFlashlight = false)
        {
            var list = new List<string>(6);
            for (int k = 0; k < 16; k++)
            {
                if ((SkillsetMask & (1u << k)) != 0)
                    list.Add(SkillsetModelInference.SkillsetKeys[k]);
            }

            if (includeFlashlight && (SkillsetMask & (1u << 16)) != 0)
                list.Add("flashlight");

            return list;
        }
    }

    /// <summary>
    /// Zero-dependency SIMD-accelerated C# float32 inference for the 16-Branch Multi-Skillset Contrastive Encoder
    /// (<c>skillset_encoder_weights.bin</c>). Produces bit-accurate 128D embeddings and 16+1 multi-label skillset scores
    /// for live dropped .osu files in &lt; 0.15 ms.
    /// </summary>
    public sealed class SkillsetModelInference
    {
        public static readonly string[] SkillsetKeys =
        {
            "snap_aim",
            "agility",
            "flow_aim",
            "precision",
            "alt_angles",
            "tap_speed",
            "stamina",
            "finger_control",
            "slider_tech",
            "fast_sliders",
            "slider_transitions",
            "density_reading",
            "high_ar",
            "gimmick",
            "consistency",
            "diff_spike"
        };

        public static readonly string[] SkillsetLabels =
        {
            "Snap / Jump Aim",
            "Agility / High-Velocity Aim",
            "Flow / Stream Aim",
            "Precision (Small CS)",
            "Alt / Sharp Angles",
            "Tap Speed & Bursts",
            "Stamina & Endurance",
            "Finger Control & Rhythm",
            "Slider Tech & Shapes",
            "Fast / Velocity Sliders",
            "Slider Transitions",
            "Density / Low-AR Reading",
            "High-AR Reaction",
            "Gimmick / Pattern Complexity",
            "Consistency",
            "Diff-Spike / Climax"
        };

        private sealed class LinearLayer
        {
            public readonly int OutDim;
            public readonly int InDim;
            public readonly float[] Weights; // [OutDim * InDim], row-major
            public readonly float[] Bias;    // [OutDim]

            public LinearLayer(int outDim, int inDim, float[] weights, float[] bias)
            {
                OutDim = outDim;
                InDim = inDim;
                Weights = weights;
                Bias = bias;
            }

            public void Forward(ReadOnlySpan<float> input, Span<float> output)
            {
                int inDim = InDim;
                int vecWidth = Vector<float>.Count;

                for (int o = 0; o < OutDim; o++)
                {
                    int rowOffset = o * inDim;
                    float sum = Bias[o];
                    int i = 0;

                    if (Vector.IsHardwareAccelerated && inDim >= vecWidth)
                    {
                        var vSum = Vector<float>.Zero;
                        for (; i <= inDim - vecWidth; i += vecWidth)
                        {
                            var vw = new Vector<float>(Weights.AsSpan(rowOffset + i, vecWidth));
                            var vx = new Vector<float>(input.Slice(i, vecWidth));
                            vSum += vw * vx;
                        }
                        sum += Vector.Sum(vSum);
                    }

                    for (; i < inDim; i++)
                        sum += Weights[rowOffset + i] * input[i];

                    output[o] = sum;
                }
            }
        }

        private sealed class LayerNorm1D
        {
            public readonly int Dim;
            public readonly float[] Gamma;
            public readonly float[] Beta;

            public LayerNorm1D(int dim, float[] gamma, float[] beta)
            {
                Dim = dim;
                Gamma = gamma;
                Beta = beta;
            }

            public void ForwardInPlace(Span<float> x)
            {
                double sum = 0.0;
                for (int i = 0; i < Dim; i++)
                    sum += x[i];
                double mean = sum / Dim;

                double varSum = 0.0;
                for (int i = 0; i < Dim; i++)
                {
                    double d = x[i] - mean;
                    varSum += d * d;
                }

                float invStd = (float)(1.0 / Math.Sqrt(varSum / Dim + 1e-5));
                float meanF = (float)mean;

                for (int i = 0; i < Dim; i++)
                    x[i] = (x[i] - meanF) * invStd * Gamma[i] + Beta[i];
            }
        }

        private readonly int inDim;
        private readonly int numBranches;
        private readonly int subDim;
        private readonly int numHeads;
        private readonly float activeThreshold;

        private readonly byte[] log1pMask;
        private readonly float[] featMean;
        private readonly float[] featInvStd;

        private readonly LinearLayer trunkFc1;
        private readonly LayerNorm1D trunkLn1;
        private readonly LinearLayer trunkFc2;
        private readonly LayerNorm1D trunkLn2;

        private readonly int[][] branchIndices;
        private readonly LinearLayer[] branchFc1;
        private readonly LinearLayer[] branchFc2;
        private readonly LinearLayer skillScoreHead;

        private SkillsetModelInference(
            int inDim,
            int numBranches,
            int subDim,
            int numHeads,
            float activeThreshold,
            byte[] log1pMask,
            float[] featMean,
            float[] featInvStd,
            LinearLayer trunkFc1,
            LayerNorm1D trunkLn1,
            LinearLayer trunkFc2,
            LayerNorm1D trunkLn2,
            int[][] branchIndices,
            LinearLayer[] branchFc1,
            LinearLayer[] branchFc2,
            LinearLayer skillScoreHead)
        {
            this.inDim = inDim;
            this.numBranches = numBranches;
            this.subDim = subDim;
            this.numHeads = numHeads;
            this.activeThreshold = activeThreshold;
            this.log1pMask = log1pMask;
            this.featMean = featMean;
            this.featInvStd = featInvStd;
            this.trunkFc1 = trunkFc1;
            this.trunkLn1 = trunkLn1;
            this.trunkFc2 = trunkFc2;
            this.trunkLn2 = trunkLn2;
            this.branchIndices = branchIndices;
            this.branchFc1 = branchFc1;
            this.branchFc2 = branchFc2;
            this.skillScoreHead = skillScoreHead;
        }

        public static SkillsetModelInference Load(string weightsBinPath)
        {
            using var fs = File.OpenRead(weightsBinPath);
            using var br = new BinaryReader(fs, Encoding.ASCII, leaveOpen: false);

            string magic = Encoding.ASCII.GetString(br.ReadBytes(8));
            if (magic != "OSUFML01")
                throw new InvalidDataException($"Unexpected model magic header: '{magic}'.");

            uint version = br.ReadUInt32();
            if (version != 1)
                throw new InvalidDataException($"Unsupported model version: {version}.");

            int inDim = (int)br.ReadUInt32();
            int numBranches = (int)br.ReadUInt32();
            int subDim = (int)br.ReadUInt32();
            int numHeads = (int)br.ReadUInt32();
            float activeThreshold = br.ReadSingle();

            byte[] log1pMask = br.ReadBytes(inDim);
            float[] featMean = readRawFloats(br, inDim);
            float[] featInvStd = readRawFloats(br, inDim);

            var trunkFc1 = readLinear(br);
            var trunkLn1 = readLayerNorm(br);
            var trunkFc2 = readLinear(br);
            var trunkLn2 = readLayerNorm(br);

            var branchIndices = new int[numBranches][];
            var branchFc1 = new LinearLayer[numBranches];
            var branchFc2 = new LinearLayer[numBranches];

            for (int k = 0; k < numBranches; k++)
            {
                int rLen = (int)br.ReadUInt32();
                int[] idxs = new int[rLen];
                for (int i = 0; i < rLen; i++)
                    idxs[i] = br.ReadInt32();

                branchIndices[k] = idxs;
                branchFc1[k] = readLinear(br);
                branchFc2[k] = readLinear(br);
            }

            var skillScoreHead = readLinear(br);

            return new SkillsetModelInference(
                inDim, numBranches, subDim, numHeads, activeThreshold,
                log1pMask, featMean, featInvStd,
                trunkFc1, trunkLn1, trunkFc2, trunkLn2,
                branchIndices, branchFc1, branchFc2, skillScoreHead);
        }

        public SkillsetPrediction Predict(VariantFeatureRecord record)
        {
            ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref record, 1));
            // Skip first 8 bytes (BeatmapId int32 + MechModsMask int32); remaining 504 bytes are the 126 float32 features.
            ReadOnlySpan<float> rawFloats = MemoryMarshal.Cast<byte, float>(bytes.Slice(8));
            return PredictFromRawFeatures(rawFloats);
        }

        public SkillsetPrediction Predict(BeatmapScoreResult scoreResult)
            => Predict(BatchBeatmapScorer.FromSingleResult(scoreResult));

        public SkillsetPrediction PredictFromRawFeatures(ReadOnlySpan<float> rawFeatures)
        {
            if (rawFeatures.Length != inDim)
                throw new ArgumentException($"Expected {inDim} features, got {rawFeatures.Length}.", nameof(rawFeatures));

            Span<float> x = stackalloc float[inDim];
            for (int i = 0; i < inDim; i++)
            {
                float v = rawFeatures[i];
                if (!float.IsFinite(v))
                    v = 0f;
                if (log1pMask[i] != 0)
                    v = MathF.Log(1f + MathF.Max(0f, v));
                v = (v - featMean[i]) * featInvStd[i];
                x[i] = Math.Clamp(v, -8f, 8f);
            }

            Span<float> t1 = stackalloc float[trunkFc1.OutDim];
            trunkFc1.Forward(x, t1);
            trunkLn1.ForwardInPlace(t1);
            applySiLU(t1);

            Span<float> t2 = stackalloc float[trunkFc2.OutDim];
            trunkFc2.Forward(t1, t2);
            trunkLn2.ForwardInPlace(t2);
            applySiLU(t2);

            float[] emb = new float[numBranches * subDim];
            int hiddenStride = 64;
            Span<float> allH = stackalloc float[numBranches * hiddenStride + trunkFc2.OutDim];
            Span<float> branchInput = stackalloc float[64 + trunkFc2.OutDim];
            Span<float> zSub = stackalloc float[subDim];

            for (int k = 0; k < numBranches; k++)
            {
                int[] idxs = branchIndices[k];
                int rLen = idxs.Length;
                var bIn = branchInput.Slice(0, rLen + t2.Length);
                for (int r = 0; r < rLen; r++)
                    bIn[r] = x[idxs[r]];
                t2.CopyTo(bIn.Slice(rLen));

                var hk = allH.Slice(k * hiddenStride, hiddenStride);
                branchFc1[k].Forward(bIn, hk);
                applySiLU(hk);

                branchFc2[k].Forward(hk, zSub);
                normalizeL2(zSub, emb.AsSpan(k * subDim, subDim));
            }

            t2.CopyTo(allH.Slice(numBranches * hiddenStride));

            float[] skills = new float[numHeads];
            skillScoreHead.Forward(allH, skills);
            for (int h = 0; h < numHeads; h++)
                skills[h] = 100f / (1f + MathF.Exp(-skills[h]));

            uint mask = 0u;
            int bestK = 0;
            float bestVal = float.NegativeInfinity;

            for (int k = 0; k < 16; k++)
            {
                if (skills[k] > bestVal)
                {
                    bestVal = skills[k];
                    bestK = k;
                }
                if (skills[k] >= activeThreshold)
                    mask |= (1u << k);
            }

            if (mask == 0u)
                mask |= (1u << bestK);

            if (numHeads >= 18 && skills[17] >= activeThreshold)
                mask |= (1u << 16);

            return new SkillsetPrediction
            {
                Embedding128 = emb,
                SkillScores18 = skills,
                SkillsetMask = mask
            };
        }

        public (double MaxEmbAbsDiff, double MaxSkillAbsDiff, int MaskMismatches) VerifyParityFixture(string stage3MetricsJsonPath)
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(stage3MetricsJsonPath));
            var fixtures = doc.RootElement.GetProperty("parity_fixture");

            double maxEmbDiff = 0.0;
            double maxSkillDiff = 0.0;
            int maskMismatches = 0;

            foreach (var item in fixtures.EnumerateArray())
            {
                var rawArr = item.GetProperty("raw_features_126");
                float[] raw = new float[inDim];
                int idx = 0;
                foreach (var v in rawArr.EnumerateArray())
                    raw[idx++] = v.GetSingle();

                var pred = PredictFromRawFeatures(raw);

                idx = 0;
                foreach (var v in item.GetProperty("expected_emb_128").EnumerateArray())
                {
                    double diff = Math.Abs(pred.Embedding128[idx++] - v.GetDouble());
                    if (diff > maxEmbDiff) maxEmbDiff = diff;
                }

                idx = 0;
                foreach (var v in item.GetProperty("expected_skills_18").EnumerateArray())
                {
                    double diff = Math.Abs(pred.SkillScores18[idx++] - v.GetDouble());
                    if (diff > maxSkillDiff) maxSkillDiff = diff;
                }

                uint expectedMask = item.GetProperty("expected_mask").GetUInt32();
                if (pred.SkillsetMask != expectedMask)
                    maskMismatches++;
            }

            return (maxEmbDiff, maxSkillDiff, maskMismatches);
        }

        private static void applySiLU(Span<float> v)
        {
            for (int i = 0; i < v.Length; i++)
            {
                float z = v[i];
                v[i] = z / (1f + MathF.Exp(-z));
            }
        }

        private static void normalizeL2(ReadOnlySpan<float> src, Span<float> dst)
        {
            double sumSq = 0.0;
            for (int i = 0; i < src.Length; i++)
                sumSq += (double)src[i] * src[i];
            float invNorm = (float)(1.0 / Math.Max(Math.Sqrt(sumSq), 1e-8));
            for (int i = 0; i < src.Length; i++)
                dst[i] = src[i] * invNorm;
        }

        private static LinearLayer readLinear(BinaryReader br)
        {
            var (rows, cols, w) = readMatrix(br);
            var (bRows, _, b) = readMatrix(br);
            if (bRows != rows)
                throw new InvalidDataException($"Linear bias dim {bRows} != weight rows {rows}.");
            return new LinearLayer(rows, cols, w, b);
        }

        private static LayerNorm1D readLayerNorm(BinaryReader br)
        {
            var (gRows, _, g) = readMatrix(br);
            var (bRows, _, b) = readMatrix(br);
            if (gRows != bRows)
                throw new InvalidDataException("LayerNorm gamma/beta length mismatch.");
            return new LayerNorm1D(gRows, g, b);
        }

        private static (int Rows, int Cols, float[] Data) readMatrix(BinaryReader br)
        {
            int rows = (int)br.ReadUInt32();
            int cols = (int)br.ReadUInt32();
            return (rows, cols, readRawFloats(br, rows * cols));
        }

        private static float[] readRawFloats(BinaryReader br, int count)
        {
            byte[] bytes = br.ReadBytes(count * sizeof(float));
            float[] arr = new float[count];
            Buffer.BlockCopy(bytes, 0, arr, 0, bytes.Length);
            return arr;
        }
    }
}
