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
            public string Label { get; }
            public float[] Centroid { get; }
            public int SampleCount { get; set; }

            public SpeakerCluster(string label, float[] initialEmbedding)
            {
                Label = label;
                Centroid = Normalize(initialEmbedding);
                SampleCount = 1;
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
                SampleCount++;
            }
        }

        private readonly List<SpeakerCluster> _clusters = new();
        private readonly float _similarityThreshold;
        private readonly float _newSpeakerThreshold;
        private readonly float _continuityBonus;
        private string _lastLabel = string.Empty;
        private float[]? _pendingNewSpeakerEmbedding;

        public SpeakerSessionTracker(
            float similarityThreshold = 0.34f,
            float newSpeakerThreshold = 0.28f,
            float continuityBonus = 0.08f)
        {
            _similarityThreshold = similarityThreshold;
            _newSpeakerThreshold = Math.Min(newSpeakerThreshold, similarityThreshold);
            _continuityBonus = continuityBonus;
        }

        public void Reset()
        {
            _clusters.Clear();
            _lastLabel = string.Empty;
            _pendingNewSpeakerEmbedding = null;
        }

        /// <summary>
        /// 抽出された声紋ベクトルを既存話者と比較し、最も近い話者ラベルまたは新規話者ラベルを返す。
        /// ・声紋が抽出できなかった短い発話（null）は直前の話者を引き継ぐ。
        /// ・連続する会話での声調ブレによる誤分割を防ぐため、直前話者には連続性バイアスを適用する。
        /// ・単発の外れ値で同一話者が別人扱いされないよう、新規話者登録は 2 回連続確認（または極めて明確な別声紋）で行う。
        /// </summary>
        public string Identify(float[]? embedding, string labelPrefix = "話者", bool allowNewSpeaker = true)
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
                float rawSim = ComputeCosineSimilarityNormalized(cluster.Centroid, norm);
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
                _pendingNewSpeakerEmbedding = null;
                // 高信頼一致時のみ代表声紋を更新し、ノイジーな発話によるドリフトを防ぐ
                if (bestRawSim >= _similarityThreshold + 0.08f)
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

            // 既存クラスタが存在する場合、単発の外れ値（早口・抑揚変化）で誤って新規話者を作らないための 2 段階確認
            if (bestCluster != null && bestRawSim >= 0.18f)
            {
                if (_pendingNewSpeakerEmbedding == null ||
                    ComputeCosineSimilarityNormalized(_pendingNewSpeakerEmbedding, norm) < 0.36f)
                {
                    _pendingNewSpeakerEmbedding = norm;
                    _lastLabel = bestCluster.Label;
                    return bestCluster.Label;
                }
            }

            _pendingNewSpeakerEmbedding = null;
            string newLabel = $"{labelPrefix} {_clusters.Count + 1}";
            _clusters.Add(new SpeakerCluster(newLabel, norm));
            _lastLabel = newLabel;
            return newLabel;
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
}
