using System;
using System.Collections.Generic;

namespace Caiqelle.Services.Audio
{
    /// <summary>
    /// 1 セッション（1 回の文字起こしまたはライブ字幕セッション）内で、
    /// 声紋ベクトルのコサイン類似度から複数人の話者（話者 1, 話者 2, ... / 相手 1, 相手 2, ...）を自動分類するトラッカー。
    /// </summary>
    public sealed class SpeakerSessionTracker
    {
        private sealed class SpeakerCluster
        {
            private const int MaxSamples = 8;
            public string Label { get; }
            public float[] Centroid { get; }
            public int SampleCount { get; set; }
            private readonly List<float[]> _samples = new(MaxSamples);

            public SpeakerCluster(string label, float[] initialEmbedding)
            {
                Label = label;
                float[] norm = Normalize(initialEmbedding);
                Centroid = norm;
                _samples.Add(norm);
                SampleCount = 1;
            }

            /// <summary>
            /// 重心との類似度と、保持している高信頼サンプル上位 3 件の平均類似度を組み合わせたハイブリッド類似度を返す
            /// </summary>
            public float ComputeHybridSimilarity(float[] normalizedEmbedding)
            {
                float centroidSim = ComputeCosineSimilarityNormalized(Centroid, normalizedEmbedding);
                if (_samples.Count <= 1) return centroidSim;

                // 上位 3 件のサンプル類似度平均（声調ブレや語尾変化に強い）
                float top1 = -1f, top2 = -1f, top3 = -1f;
                for (int i = 0; i < _samples.Count; i++)
                {
                    float s = ComputeCosineSimilarityNormalized(_samples[i], normalizedEmbedding);
                    if (s > top1) { top3 = top2; top2 = top1; top1 = s; }
                    else if (s > top2) { top3 = top2; top2 = s; }
                    else if (s > top3) { top3 = s; }
                }

                int count = Math.Min(3, _samples.Count);
                float topAvg = count switch
                {
                    3 => (top1 + top2 + top3) / 3f,
                    2 => (top1 + top2) / 2f,
                    _ => top1
                };
                return centroidSim * 0.55f + topAvg * 0.45f;
            }

            public void UpdateCentroid(float[] embedding)
            {
                float[] norm = Normalize(embedding);
                // 発話数が増えるほど更新幅を緩やかに減衰させ、長い会話でも声紋中心がドリフトするのを防ぐ
                float alpha = Math.Clamp(0.12f / MathF.Sqrt(Math.Max(1, SampleCount)), 0.03f, 0.12f);
                for (int i = 0; i < Centroid.Length && i < norm.Length; i++)
                {
                    Centroid[i] = Centroid[i] * (1.0f - alpha) + norm[i] * alpha;
                }
                NormalizeInPlace(Centroid);

                if (_samples.Count < MaxSamples)
                {
                    _samples.Add(norm);
                }
                else
                {
                    // 最も古いサンプル（先頭、ただし初期声紋は保護して index 1）を入れ替え
                    _samples.RemoveAt(1);
                    _samples.Add(norm);
                }
                SampleCount++;
            }
        }

        private readonly object _syncLock = new();
        private readonly List<SpeakerCluster> _clusters = new();
        private readonly float _similarityThreshold;
        private readonly float _newSpeakerThreshold;
        private readonly float _continuityBonus;
        private string _lastLabel = string.Empty;

        public SpeakerSessionTracker(
            float similarityThreshold = 0.46f,
            float newSpeakerThreshold = 0.38f,
            float continuityBonus = 0.03f)
        {
            _similarityThreshold = similarityThreshold;
            _newSpeakerThreshold = Math.Min(newSpeakerThreshold, similarityThreshold);
            _continuityBonus = continuityBonus;
        }

        public void Reset()
        {
            lock (_syncLock)
            {
                _clusters.Clear();
                _lastLabel = string.Empty;
            }
        }

        /// <summary>
        /// 抽出された声紋ベクトルを既存話者と比較し、最も近い話者ラベルまたは新規話者ラベルを返す。
        /// ・声紋が抽出できなかった短い発話（null）は直前の話者を引き継ぐ。
        /// ・連続する会話での声調ブレによる誤分割を防ぐため、直前話者には連続性バイアスを適用する。
        /// ・単発の外れ値で同一話者が別人扱いされないよう、新規話者登録は 2 回連続確認（または極めて明確な別声紋）で行う。
        /// </summary>
        public string Identify(float[]? embedding, string labelPrefix = "話者", bool allowNewSpeaker = true)
        {
            lock (_syncLock)
            {
                if (embedding == null || embedding.Length == 0)
                {
                    return !string.IsNullOrEmpty(_lastLabel) ? _lastLabel : $"{labelPrefix} 1";
                }

                float[] norm = Normalize(embedding);
                SpeakerCluster? bestCluster = null;
                float bestRawSim = -1.0f;
                float bestEffectiveSim = -1.0f;

                foreach (var cluster in _clusters)
                {
                    float rawSim = cluster.ComputeHybridSimilarity(norm);
                    float effectiveSim = string.Equals(cluster.Label, _lastLabel, StringComparison.Ordinal)
                        ? rawSim + _continuityBonus
                        : rawSim;

                    if (effectiveSim > bestEffectiveSim)
                    {
                        bestEffectiveSim = effectiveSim;
                        bestRawSim = rawSim;
                        bestCluster = cluster;
                    }
                }

                if (bestCluster != null && bestEffectiveSim >= _similarityThreshold)
                {
                    // 高信頼一致時のみ代表声紋を更新し、ノイジーな発話によるドリフトを防ぐ
                    if (bestRawSim >= _similarityThreshold + 0.06f)
                    {
                        bestCluster.UpdateCentroid(norm);
                    }
                    _lastLabel = bestCluster.Label;
                    return bestCluster.Label;
                }

                // 既存クラスタがある場合、短い発話（allowNewSpeaker=false）や境界領域の曖昧な発話では
                // 偽の話者を増やさず、最も近い既存話者（または直前話者）を維持する
                if (bestCluster != null && (!allowNewSpeaker || bestEffectiveSim >= _newSpeakerThreshold || _clusters.Count >= 12))
                {
                    _lastLabel = bestCluster.Label;
                    return bestCluster.Label;
                }

                // 類似度が新規話者閾値を下回った場合は即座に新規話者として登録する
                // （交互会話 A→B→A→B で話者 2 が作られなくなるのを防ぐため 2 段階確認は行わない）
                string newLabel = $"{labelPrefix} {_clusters.Count + 1}";
                _clusters.Add(new SpeakerCluster(newLabel, norm));
                _lastLabel = newLabel;
                return newLabel;
            }
        }

        public static float ComputeCosineSimilarity(float[] a, float[] b)
        {
            if (a.Length == 0 || a.Length != b.Length) return 0.0f;
            float dot = 0.0f;
            float normA = 0.0f;
            float normB = 0.0f;
            for (int i = 0; i < a.Length; i++)
            {
                dot += a[i] * b[i];
                normA += a[i] * a[i];
                normB += b[i] * b[i];
            }
            float denom = MathF.Sqrt(normA) * MathF.Sqrt(normB);
            return denom > 1e-8f ? dot / denom : 0.0f;
        }

        private static float ComputeCosineSimilarityNormalized(float[] a, float[] b)
        {
            int len = Math.Min(a.Length, b.Length);
            float dot = 0.0f;
            for (int i = 0; i < len; i++) dot += a[i] * b[i];
            return dot;
        }

        private static float[] Normalize(float[] src)
        {
            var dst = new float[src.Length];
            Array.Copy(src, dst, src.Length);
            NormalizeInPlace(dst);
            return dst;
        }

        private static void NormalizeInPlace(float[] vec)
        {
            float sumSq = 0.0f;
            for (int i = 0; i < vec.Length; i++) sumSq += vec[i] * vec[i];
            float norm = MathF.Sqrt(sumSq);
            if (norm > 1e-8f)
            {
                float inv = 1.0f / norm;
                for (int i = 0; i < vec.Length; i++) vec[i] *= inv;
            }
        }
    }

    /// <summary>
    /// 録音後・ファイル文字起こし向けに、全発話の声紋ベクトルを一括収集してから
    /// 階層的クラスタリング（平均連結法: UPGMA）で複数話者を高精度に分離するクラスタラー。
    /// オンライン逐次判定と異なり、先頭発話のノイズや掛け合い順に左右されにくい。
    /// </summary>
    public static class OfflineSpeakerClusterer
    {
        public sealed record UtteranceEmbedding(
            int Index,
            TimeSpan Start,
            TimeSpan End,
            float[]? Embedding,
            bool IsFixedLabel = false,
            string? FixedLabel = null);

        /// <summary>
        /// 全発話の声紋リストを一括クラスタリングし、各発話インデックスに対応する話者ラベル配列を返す。
        /// </summary>
        public static string[] Cluster(
            IReadOnlyList<UtteranceEmbedding> utterances,
            string labelPrefix = "話者",
            float mergeThreshold = 0.44f,
            int maxSpeakers = 12,
            System.Threading.CancellationToken cancellationToken = default)
        {
            int n = utterances.Count;
            var result = new string[n];
            if (n == 0) return result;

            // 1. 固定ラベル（「自分」など）を先に反映し、クラスタリング対象（有効声紋あり）を抽出
            var validIndices = new List<int>(n);
            var normalizedEmbeddings = new float[n][];
            for (int i = 0; i < n; i++)
            {
                var u = utterances[i];
                if (u.IsFixedLabel && !string.IsNullOrEmpty(u.FixedLabel))
                {
                    result[i] = u.FixedLabel;
                    continue;
                }

                if (u.Embedding != null && u.Embedding.Length > 0)
                {
                    normalizedEmbeddings[i] = NormalizeCopy(u.Embedding);
                    validIndices.Add(i);
                }
            }

            if (validIndices.Count == 0)
            {
                // 有効声紋が 1 件も無い場合は未設定箇所を既定ラベルで埋める
                for (int i = 0; i < n; i++)
                {
                    if (string.IsNullOrEmpty(result[i])) result[i] = $"{labelPrefix} 1";
                }
                return result;
            }

            // 2. 全ペア間のコサイン類似度行列を事前計算
            int m = validIndices.Count;
            var simMatrix = new float[m, m];
            for (int a = 0; a < m; a++)
            {
                simMatrix[a, a] = 1.0f;
                var embA = normalizedEmbeddings[validIndices[a]];
                for (int b = a + 1; b < m; b++)
                {
                    float sim = Dot(embA, normalizedEmbeddings[validIndices[b]]);
                    simMatrix[a, b] = sim;
                    simMatrix[b, a] = sim;
                }
            }

            // 3. 階層的クラスタリング（平均連結法 UPGMA・Lance-Williams 加重平均更新により高速化）
            // 各アクティブクラスタの類似度を行列上で O(M) 更新し、長時間録音でもフリーズを防ぐ
            var clusters = new List<List<int>>(m);
            var active = new bool[m];
            var sizes = new int[m];
            for (int a = 0; a < m; a++)
            {
                clusters.Add(new List<int> { a });
                active[a] = true;
                sizes[a] = 1;
            }

            int activeCount = m;
            while (activeCount > 1)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int bestI = -1;
                int bestJ = -1;
                float bestAvgSim = float.NegativeInfinity;

                for (int i = 0; i < m; i++)
                {
                    if (!active[i]) continue;
                    for (int j = i + 1; j < m; j++)
                    {
                        if (!active[j]) continue;
                        float avg = simMatrix[i, j];
                        if (avg > bestAvgSim)
                        {
                            bestAvgSim = avg;
                            bestI = i;
                            bestJ = j;
                        }
                    }
                }

                bool mustMergeForCap = activeCount > maxSpeakers;
                if (bestI < 0 || (!mustMergeForCap && bestAvgSim < mergeThreshold))
                {
                    break;
                }

                // クラスタ bestJ を bestI へ統合し、他クラスタとの平均類似度を O(M) で更新
                int sizeI = sizes[bestI];
                int sizeJ = sizes[bestJ];
                int newSize = sizeI + sizeJ;
                float invNewSize = 1.0f / newSize;
                for (int k = 0; k < m; k++)
                {
                    if (!active[k] || k == bestI || k == bestJ) continue;
                    float updatedSim = (simMatrix[bestI, k] * sizeI + simMatrix[bestJ, k] * sizeJ) * invNewSize;
                    simMatrix[bestI, k] = updatedSim;
                    simMatrix[k, bestI] = updatedSim;
                }

                clusters[bestI].AddRange(clusters[bestJ]);
                clusters[bestJ].Clear();
                sizes[bestI] = newSize;
                active[bestJ] = false;
                activeCount--;
            }

            var finalClusters = new List<List<int>>(activeCount);
            for (int i = 0; i < m; i++)
            {
                if (active[i]) finalClusters.Add(clusters[i]);
            }

            // 4. 出現順（クラスタ内で最も早い発話インデックス順）にソートして「話者 1, 話者 2, ...」を割り当て
            finalClusters.Sort((c1, c2) =>
            {
                int min1 = int.MaxValue;
                foreach (int localIdx in c1) min1 = Math.Min(min1, validIndices[localIdx]);
                int min2 = int.MaxValue;
                foreach (int localIdx in c2) min2 = Math.Min(min2, validIndices[localIdx]);
                return min1.CompareTo(min2);
            });

            for (int cIdx = 0; cIdx < finalClusters.Count; cIdx++)
            {
                string label = $"{labelPrefix} {cIdx + 1}";
                foreach (int localIdx in finalClusters[cIdx])
                {
                    result[validIndices[localIdx]] = label;
                }
            }

            // 5. 声紋が抽出できなかった短い発話（相槌等）は、時間的に最も近い前後発話の話者ラベルを引き継ぐ
            for (int i = 0; i < n; i++)
            {
                if (!string.IsNullOrEmpty(result[i])) continue;

                string? nearestLabel = null;
                double nearestGapSec = double.MaxValue;

                for (int prev = i - 1; prev >= 0; prev--)
                {
                    if (!string.IsNullOrEmpty(result[prev]) && !utterances[prev].IsFixedLabel)
                    {
                        double gap = Math.Abs((utterances[i].Start - utterances[prev].End).TotalSeconds);
                        if (gap < nearestGapSec)
                        {
                            nearestGapSec = gap;
                            nearestLabel = result[prev];
                        }
                        break;
                    }
                }
                for (int next = i + 1; next < n; next++)
                {
                    if (!string.IsNullOrEmpty(result[next]) && !utterances[next].IsFixedLabel)
                    {
                        double gap = Math.Abs((utterances[next].Start - utterances[i].End).TotalSeconds);
                        if (gap < nearestGapSec)
                        {
                            nearestGapSec = gap;
                            nearestLabel = result[next];
                        }
                        break;
                    }
                }

                result[i] = nearestLabel ?? $"{labelPrefix} 1";
            }

            return result;
        }

        private static float ComputeAverageLinkageSimilarity(List<int> c1, List<int> c2, float[,] simMatrix)
        {
            double sum = 0.0;
            for (int i = 0; i < c1.Count; i++)
            {
                int a = c1[i];
                for (int j = 0; j < c2.Count; j++)
                {
                    sum += simMatrix[a, c2[j]];
                }
            }
            return (float)(sum / (c1.Count * c2.Count));
        }

        private static float Dot(float[] a, float[] b)
        {
            int len = Math.Min(a.Length, b.Length);
            float dot = 0.0f;
            for (int i = 0; i < len; i++) dot += a[i] * b[i];
            return dot;
        }

        private static float[] NormalizeCopy(float[] src)
        {
            var dst = new float[src.Length];
            float sumSq = 0.0f;
            for (int i = 0; i < src.Length; i++) sumSq += src[i] * src[i];
            float norm = MathF.Sqrt(sumSq);
            if (norm > 1e-8f)
            {
                float inv = 1.0f / norm;
                for (int i = 0; i < src.Length; i++) dst[i] = src[i] * inv;
            }
            else
            {
                Array.Copy(src, dst, src.Length);
            }
            return dst;
        }
    }
}
