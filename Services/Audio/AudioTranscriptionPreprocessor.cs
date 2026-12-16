using System;
using System.Collections.Generic;
using System.IO;
using NAudio.Wave;

namespace Caiqelle.Services.Audio
{
    /// <summary>
    /// VAD で抽出された発話区間（16kHz Mono Float32 と元クリップ先頭からのオフセット）
    /// </summary>
    public sealed record SpeechChunk(TimeSpan Offset, float[] Samples);

    /// <summary>
    /// Whisper 推論前の高速音声前処理パイプライン：
    /// 1. アンチエイリアシング（7.4kHz 2次バタワースローパス）付き 16kHz Mono 変換
    /// 2. RMS ベース自動音量正規化（小声・遠いマイクを -18 dBFS 目標へ持ち上げ、無音は増幅しない）
    /// 3. 軽量エネルギー VAD（適応ノイズフロアにより長い無音区間を安全にスキップし、速度向上と幻覚抑制を両立）
    /// </summary>
    public static class AudioTranscriptionPreprocessor
    {
        public const int WhisperSampleRate = 16000;
        private const int FrameSamples = 480;          // 30ms @ 16kHz
        private const int PrePadFrames = 5;            // 発話前マージン 150ms
        private const int HangoverFrames = 12;         // 発話後マージン 360ms
        private const int MergeGapFrames = 20;         // 600ms 未満の短い無音は統合
        private const int MinSpeechFrames = 8;         // 240ms 未満の単発ノイズを除外
        private const int MaxChunkFrames = 500;        // 通常文字起こし用：最大 15.0 秒ごとに低エネルギーの谷間で分割（単語分断を防止）
        private const int MinSplitSearchOffset = 200;  // 最低 6.0 秒以降から切れ目を探索
        private const float TargetRms = 0.125f;        // 約 -18 dBFS
        private const float MaxAutoGain = 5.5f;        // 最大 +14.8 dB（背景ノイズの過増幅による誤変換を防止）
        private const float SilenceFloorRms = 0.0015f; // これ未満は完全無音とみなし増幅しない

        /// <summary>
        /// AudioClipSnapshot を Whisper 推論向けに前処理し、発話区間ごとのチャンク列を返す
        /// </summary>
        public static IReadOnlyList<SpeechChunk> PrepareForWhisper(AudioClipSnapshot clip)
        {
            float[] mono16k = ConvertToFiltered16kHzMono(clip);
            if (mono16k.Length == 0)
            {
                return Array.Empty<SpeechChunk>();
            }

            NormalizeQuietAudioInPlace(mono16k);
            return ExtractSpeechChunks(mono16k);
        }

        /// <summary>
        /// WAV / M4A / MP3 音声ファイルを読み込み、16kHz Mono Float32 + 音量正規化 + VAD チャンク列へ変換する
        /// </summary>
        public static IReadOnlyList<SpeechChunk> PrepareFileForTranscription(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                throw new FileNotFoundException("指定された音声ファイルが見つかりません。", filePath);
            }

            float[] mono16k = ReadAudioFileToFiltered16kHzMono(filePath);
            if (mono16k.Length == 0)
            {
                return Array.Empty<SpeechChunk>();
            }

            NormalizeQuietAudioInPlace(mono16k);
            return ExtractSpeechChunks(mono16k);
        }

        /// <summary>
        /// WAV / M4A / MP3 ファイルを NAudio AudioFileReader で読み込み、7.4kHz ローパス＋16kHz Mono Float32 へ変換する
        /// </summary>
        public static float[] ReadAudioFileToFiltered16kHzMono(string filePath)
        {
            using var reader = new AudioFileReader(filePath);
            ISampleProvider sampleProvider = reader;
            int sampleRate = sampleProvider.WaveFormat.SampleRate;
            int channels = Math.Max(1, sampleProvider.WaveFormat.Channels);

            var monoList = new List<float>(sampleRate * 10);
            float[] readBuf = new float[channels * 4096];
            float invCh = 1.0f / channels;

            int samplesRead;
            while ((samplesRead = sampleProvider.Read(readBuf.AsSpan())) > 0)
            {
                int frames = samplesRead / channels;
                for (int f = 0; f < frames; f++)
                {
                    float sum = 0.0f;
                    int baseIdx = f * channels;
                    for (int ch = 0; ch < channels; ch++)
                    {
                        sum += readBuf[baseIdx + ch];
                    }
                    monoList.Add(sum * invCh);
                }
            }

            if (monoList.Count == 0)
            {
                return Array.Empty<float>();
            }

            float[] monoSrc = monoList.ToArray();
            ApplyButterworthHighPassInPlace(monoSrc, sampleRate, cutoffHz: 80.0);
            return ResampleTo16kHzCubic(monoSrc, sampleRate);
        }

        /// <summary>
        /// ライブ文字起こしのスライディングウィンドウ向け：VAD 分割を行わず 16kHz Mono 変換＋音量正規化のみを実行する。
        /// 全体が無音の場合は空配列を返す。
        /// </summary>
        public static float[] PrepareSingleWindowForWhisper(AudioClipSnapshot clip)
        {
            float[] mono16k = ConvertToFiltered16kHzMono(clip);
            if (mono16k.Length == 0) return Array.Empty<float>();

            float maxRms = 0.0f;
            int frameCount = Math.Max(1, mono16k.Length / FrameSamples);
            for (int f = 0; f < frameCount; f++)
            {
                int start = f * FrameSamples;
                int len = Math.Min(FrameSamples, mono16k.Length - start);
                float rms = ComputeRms(mono16k, start, len);
                if (rms > maxRms) maxRms = rms;
            }

            // 発話エネルギーが乏しい無音ウィンドウはスキップ
            if (maxRms < 0.004f)
            {
                return Array.Empty<float>();
            }

            NormalizeQuietAudioInPlace(mono16k);
            return mono16k;
        }

        /// <summary>
        /// 推論直前に前後へ無音パディング（既定 0.20 秒）を付与し、語頭・語尾の文字欠けを防止する
        /// </summary>
        public static float[] PadSilence(float[] mono16k, double padSeconds = 0.20)
        {
            if (mono16k == null || mono16k.Length == 0) return Array.Empty<float>();
            if (padSeconds <= 0.0) return mono16k;

            int padSamples = Math.Max(0, (int)Math.Round(padSeconds * WhisperSampleRate));
            if (padSamples == 0) return mono16k;

            var padded = new float[mono16k.Length + padSamples * 2];
            Buffer.BlockCopy(mono16k, 0, padded, padSamples * sizeof(float), mono16k.Length * sizeof(float));
            return padded;
        }

        /// <summary>
        /// 16kHz Mono 音声の末尾 tailSeconds 秒間が無音（息継ぎ・語尾の切れ目）かどうかを判定する
        /// </summary>
        public static bool IsTailSilent(float[] mono16k, double tailSeconds = 0.65)
        {
            int tailSamples = Math.Max(FrameSamples, (int)Math.Round(tailSeconds * WhisperSampleRate));
            if (mono16k.Length < tailSamples) return false;

            int start = mono16k.Length - tailSamples;
            float tailRms = ComputeRms(mono16k, start, tailSamples);
            return tailRms < 0.015f;
        }

        /// <summary>
        /// 2次バタワースローパス（7.4kHz）を通してから 16kHz Mono Float32 へ高品質変換する
        /// </summary>
        public static float[] ConvertToFiltered16kHzMono(AudioClipSnapshot clip)
        {
            if (clip == null || clip.PcmBytes.Length < clip.BytesPerFrame || clip.SampleRate <= 0 || clip.Channels <= 0)
            {
                return Array.Empty<float>();
            }

            int totalFrames = clip.PcmBytes.Length / clip.BytesPerFrame;
            if (totalFrames == 0) return Array.Empty<float>();

            // 1. モノラル Float32 列へ展開
            var monoSrc = new float[totalFrames];
            byte[] pcm = clip.PcmBytes;
            int channels = clip.Channels;
            int bits = clip.BitsPerSample;
            int bytesPerFrame = clip.BytesPerFrame;

            if (bits == 24)
            {
                const float inv24 = 1.0f / 8388608.0f;
                float invCh = 1.0f / channels;
                for (int f = 0; f < totalFrames; f++)
                {
                    int baseOff = f * bytesPerFrame;
                    float sum = 0.0f;
                    for (int ch = 0; ch < channels; ch++)
                    {
                        int pos = baseOff + ch * 3;
                        int val = pcm[pos] | (pcm[pos + 1] << 8) | ((sbyte)pcm[pos + 2] << 16);
                        sum += val * inv24;
                    }
                    monoSrc[f] = sum * invCh;
                }
            }
            else
            {
                const float inv16 = 1.0f / 32768.0f;
                float invCh = 1.0f / channels;
                for (int f = 0; f < totalFrames; f++)
                {
                    int baseOff = f * bytesPerFrame;
                    float sum = 0.0f;
                    for (int ch = 0; ch < channels; ch++)
                    {
                        int pos = baseOff + ch * 2;
                        short s = (short)(pcm[pos] | (pcm[pos + 1] << 8));
                        sum += s * inv16;
                    }
                    monoSrc[f] = sum * invCh;
                }
            }

            // 2. 80Hz ハイパスフィルタで DC オフセット・空調・机振動などの低周波ノイズを除去
            ApplyButterworthHighPassInPlace(monoSrc, clip.SampleRate, cutoffHz: 80.0);

            // 3. 7.4kHz ローパス + Catmull-Rom 3次スプライン補間で 16kHz へ高品質変換
            return ResampleTo16kHzCubic(monoSrc, clip.SampleRate);
        }

        /// <summary>
        /// 小音量の音声を -18 dBFS 目標へ安全に自動正規化する（完全無音クリップは増幅しない）
        /// </summary>
        public static void NormalizeQuietAudioInPlace(float[] samples)
        {
            if (samples.Length == 0) return;

            int frameCount = Math.Max(1, samples.Length / FrameSamples);
            var frameRms = new float[frameCount];
            float maxRms = 0.0f;

            for (int f = 0; f < frameCount; f++)
            {
                int start = f * FrameSamples;
                int len = Math.Min(FrameSamples, samples.Length - start);
                float rms = ComputeRms(samples, start, len);
                frameRms[f] = rms;
                if (rms > maxRms) maxRms = rms;
            }

            if (maxRms < SilenceFloorRms)
            {
                // 完全無音に近いクリップはノイズ増幅を避けるためそのままにする
                return;
            }

            // 有音フレーム（最大 RMS の 25% 以上）の平均 RMS から適切なゲインを算出
            float activeThresh = Math.Max(SilenceFloorRms, maxRms * 0.25f);
            double activeSum = 0.0;
            int activeCount = 0;
            for (int f = 0; f < frameCount; f++)
            {
                if (frameRms[f] >= activeThresh)
                {
                    activeSum += frameRms[f];
                    activeCount++;
                }
            }

            float activeRms = activeCount > 0 ? (float)(activeSum / activeCount) : maxRms;
            if (activeRms >= TargetRms * 0.85f)
            {
                return;
            }

            float gain = Math.Clamp(TargetRms / Math.Max(activeRms, SilenceFloorRms), 1.0f, MaxAutoGain);
            for (int i = 0; i < samples.Length; i++)
            {
                float amplified = samples[i] * gain;
                // ピーク超過時のみソフトリミットで音割れ防止
                if (MathF.Abs(amplified) > 0.90f)
                {
                    float sign = amplified >= 0 ? 1.0f : -1.0f;
                    float excess = MathF.Abs(amplified) - 0.90f;
                    amplified = sign * (0.90f + 0.09f * MathF.Tanh(excess / 0.09f));
                }
                samples[i] = amplified;
            }
        }

        /// <summary>
        /// 軽量エネルギー VAD で発話区間のみを抽出する（元タイムスタンプを Offset として正確に保持）
        /// </summary>
        public static IReadOnlyList<SpeechChunk> ExtractSpeechChunks(float[] mono16k)
        {
            if (mono16k.Length == 0) return Array.Empty<SpeechChunk>();

            int frameCount = (mono16k.Length + FrameSamples - 1) / FrameSamples;
            var frameRms = new float[frameCount];
            var sortedRms = new float[frameCount];
            float maxRms = 0.0f;

            for (int f = 0; f < frameCount; f++)
            {
                int start = f * FrameSamples;
                int len = Math.Min(FrameSamples, mono16k.Length - start);
                float rms = ComputeRms(mono16k, start, len);
                frameRms[f] = rms;
                sortedRms[f] = rms;
                if (rms > maxRms) maxRms = rms;
            }

            if (maxRms < SilenceFloorRms)
            {
                return Array.Empty<SpeechChunk>();
            }

            // 6 秒以下の短いクリップは分割せずそのまま 1 チャンクとして処理（語脈維持）
            if (mono16k.Length <= WhisperSampleRate * 6)
            {
                return new[] { new SpeechChunk(TimeSpan.Zero, mono16k) };
            }

            Array.Sort(sortedRms);
            float noiseFloor = sortedRms[Math.Clamp((int)(frameCount * 0.20), 0, frameCount - 1)];
            float speechThreshold = Math.Clamp(Math.Max(0.008f, noiseFloor * 2.8f), 0.008f, 0.032f);

            var isSpeech = new bool[frameCount];
            int hangover = 0;
            for (int f = 0; f < frameCount; f++)
            {
                if (frameRms[f] >= speechThreshold)
                {
                    isSpeech[f] = true;
                    hangover = HangoverFrames;
                }
                else if (hangover > 0)
                {
                    isSpeech[f] = true;
                    hangover--;
                }
            }

            // 生の発話区間リストを作成（発話前パディング適用）
            var rawRanges = new List<(int StartFrame, int EndFrame)>();
            int idx = 0;
            while (idx < frameCount)
            {
                if (!isSpeech[idx])
                {
                    idx++;
                    continue;
                }

                int start = Math.Max(0, idx - PrePadFrames);
                while (idx < frameCount && isSpeech[idx])
                {
                    idx++;
                }
                int end = idx;
                if (end - start >= MinSpeechFrames)
                {
                    rawRanges.Add((start, end));
                }
            }

            if (rawRanges.Count == 0)
            {
                // 有音が存在するのに VAD 閾値で落ちた場合は取りこぼし防止のため全体を返す
                return new[] { new SpeechChunk(TimeSpan.Zero, mono16k) };
            }

            // 短い無音ギャップ（600ms 未満）で区切られた近接区間を統合
            var merged = new List<(int StartFrame, int EndFrame)> { rawRanges[0] };
            for (int i = 1; i < rawRanges.Count; i++)
            {
                var prev = merged[^1];
                var curr = rawRanges[i];
                if (curr.StartFrame - prev.EndFrame <= MergeGapFrames)
                {
                    merged[^1] = (prev.StartFrame, Math.Max(prev.EndFrame, curr.EndFrame));
                }
                else
                {
                    merged.Add(curr);
                }
            }

            var chunks = new List<SpeechChunk>(merged.Count);
            foreach (var (startFrame, endFrame) in merged)
            {
                // 長い連続発話は最大 6 秒ごとに最も静かな谷間（息継ぎ等）で分割し、テキストをリアルタイム表示させる
                foreach (var (subStart, subEnd) in SplitLongRangeAtLowestEnergy(startFrame, endFrame, frameRms))
                {
                    int startSample = subStart * FrameSamples;
                    int endSample = Math.Min(mono16k.Length, subEnd * FrameSamples);
                    int length = endSample - startSample;
                    if (length <= 0) continue;

                    var slice = new float[length];
                    Array.Copy(mono16k, startSample, slice, 0, length);
                    var offset = TimeSpan.FromSeconds((double)startSample / WhisperSampleRate);
                    chunks.Add(new SpeechChunk(offset, slice));
                }
            }

            return chunks;
        }

        private static IEnumerable<(int StartFrame, int EndFrame)> SplitLongRangeAtLowestEnergy(int startFrame, int endFrame, float[] frameRms)
        {
            int cur = startFrame;
            while (endFrame - cur > MaxChunkFrames)
            {
                int searchFrom = cur + MinSplitSearchOffset;
                int searchTo = Math.Min(endFrame - MinSpeechFrames, cur + MaxChunkFrames);
                if (searchTo <= searchFrom)
                {
                    yield return (cur, cur + MaxChunkFrames);
                    cur += MaxChunkFrames;
                    continue;
                }

                int bestSplit = searchTo;
                float minEnergy = float.MaxValue;
                for (int f = searchFrom; f <= searchTo; f++)
                {
                    float e = frameRms[f];
                    if (e < minEnergy)
                    {
                        minEnergy = e;
                        bestSplit = f;
                    }
                }

                yield return (cur, bestSplit);
                cur = bestSplit;
            }

            if (endFrame > cur)
            {
                yield return (cur, endFrame);
            }
        }

        private static float ComputeRms(float[] samples, int start, int length)
        {
            if (length <= 0) return 0.0f;
            double sumSq = 0.0;
            int end = start + length;
            for (int i = start; i < end; i++)
            {
                float s = samples[i];
                sumSq += s * s;
            }
            return (float)Math.Sqrt(sumSq / length);
        }

        /// <summary>
        /// 7.4kHz 2次バタワースローパス + Catmull-Rom 3次スプライン補間で 16kHz へ高品質リサンプリングする
        /// </summary>
        private static float[] ResampleTo16kHzCubic(float[] monoSrc, int sampleRate)
        {
            if (sampleRate == WhisperSampleRate)
            {
                return monoSrc;
            }

            if (sampleRate > WhisperSampleRate)
            {
                ApplyButterworthLowPassInPlace(monoSrc, sampleRate, cutoffHz: 7400.0);
            }

            int srcLen = monoSrc.Length;
            double ratio = (double)sampleRate / WhisperSampleRate;
            int outLen = Math.Max(1, (int)(srcLen / ratio));
            var output = new float[outLen];

            for (int i = 0; i < outLen; i++)
            {
                double srcPos = i * ratio;
                int i1 = Math.Min((int)srcPos, srcLen - 1);
                int i0 = Math.Max(0, i1 - 1);
                int i2 = Math.Min(srcLen - 1, i1 + 1);
                int i3 = Math.Min(srcLen - 1, i1 + 2);
                float t = (float)(srcPos - i1);

                float p0 = monoSrc[i0];
                float p1 = monoSrc[i1];
                float p2 = monoSrc[i2];
                float p3 = monoSrc[i3];

                float t2 = t * t;
                float t3 = t2 * t;
                float sample = 0.5f * (
                    (2.0f * p1) +
                    (-p0 + p2) * t +
                    (2.0f * p0 - 5.0f * p1 + 4.0f * p2 - p3) * t2 +
                    (-p0 + 3.0f * p1 - 3.0f * p2 + p3) * t3);
                output[i] = Math.Clamp(sample, -1.0f, 1.0f);
            }

            return output;
        }

        /// <summary>
        /// 2次バタワースハイパスフィルタ（80Hz: 空調ハム・PCファン・机の振動・DCオフセット除去）
        /// </summary>
        private static void ApplyButterworthHighPassInPlace(float[] samples, int sampleRate, double cutoffHz)
        {
            if (samples.Length == 0 || sampleRate <= 0) return;
            double clampedCutoff = Math.Min(cutoffHz, sampleRate * 0.45);
            double w0 = 2.0 * Math.PI * clampedCutoff / sampleRate;
            double cosW0 = Math.Cos(w0);
            double sinW0 = Math.Sin(w0);
            double alpha = sinW0 / Math.Sqrt(2.0);

            double b0 = (1.0 + cosW0) * 0.5;
            double b1 = -(1.0 + cosW0);
            double b2 = (1.0 + cosW0) * 0.5;
            double a0 = 1.0 + alpha;
            double a1 = -2.0 * cosW0;
            double a2 = 1.0 - alpha;

            float nb0 = (float)(b0 / a0);
            float nb1 = (float)(b1 / a0);
            float nb2 = (float)(b2 / a0);
            float na1 = (float)(a1 / a0);
            float na2 = (float)(a2 / a0);

            float x1 = 0, x2 = 0, y1 = 0, y2 = 0;
            for (int i = 0; i < samples.Length; i++)
            {
                float x0 = samples[i];
                float y0 = nb0 * x0 + nb1 * x1 + nb2 * x2 - na1 * y1 - na2 * y2;
                x2 = x1;
                x1 = x0;
                y2 = y1;
                y1 = y0;
                samples[i] = y0;
            }
        }

        /// <summary>
        /// 2次バタワースローパスフィルタ（RBJ Audio EQ Cookbook 係数）
        /// </summary>
        private static void ApplyButterworthLowPassInPlace(float[] samples, int sampleRate, double cutoffHz)
        {
            double clampedCutoff = Math.Min(cutoffHz, sampleRate * 0.45);
            double w0 = 2.0 * Math.PI * clampedCutoff / sampleRate;
            double cosW0 = Math.Cos(w0);
            double sinW0 = Math.Sin(w0);
            double alpha = sinW0 / Math.Sqrt(2.0); // Q = 1 / sqrt(2)

            double b0 = (1.0 - cosW0) * 0.5;
            double b1 = 1.0 - cosW0;
            double b2 = (1.0 - cosW0) * 0.5;
            double a0 = 1.0 + alpha;
            double a1 = -2.0 * cosW0;
            double a2 = 1.0 - alpha;

            float nb0 = (float)(b0 / a0);
            float nb1 = (float)(b1 / a0);
            float nb2 = (float)(b2 / a0);
            float na1 = (float)(a1 / a0);
            float na2 = (float)(a2 / a0);

            float x1 = 0, x2 = 0, y1 = 0, y2 = 0;
            for (int i = 0; i < samples.Length; i++)
            {
                float x0 = samples[i];
                float y0 = nb0 * x0 + nb1 * x1 + nb2 * x2 - na1 * y1 - na2 * y2;
                x2 = x1;
                x1 = x0;
                y2 = y1;
                y1 = y0;
                samples[i] = y0;
            }
        }

        /// <summary>
        /// 話者声紋抽出（3D-Speaker）向けに、無音や環境ノイズ区間を取り除いた純粋な有声サンプルのみを連結して返す。
        /// 無音が混ざると声紋ベクトルがノイズ方向へ引っ張られ同一話者が誤分割されるため、ここでクリーン化する。
        /// </summary>
        public static float[] ExtractVoicedSamplesForSpeaker(float[] mono16k)
        {
            if (mono16k == null || mono16k.Length == 0) return Array.Empty<float>();

            int frameCount = (mono16k.Length + FrameSamples - 1) / FrameSamples;
            var frameRms = new float[frameCount];
            float peakRms = 0.0f;

            for (int f = 0; f < frameCount; f++)
            {
                int start = f * FrameSamples;
                int len = Math.Min(FrameSamples, mono16k.Length - start);
                float rms = ComputeRms(mono16k, start, len);
                frameRms[f] = rms;
                if (rms > peakRms) peakRms = rms;
            }

            if (peakRms < SilenceFloorRms)
            {
                return Array.Empty<float>();
            }

            float threshold = Math.Max(0.014f, peakRms * 0.14f);
            var isVoiced = new bool[frameCount];
            for (int f = 0; f < frameCount; f++)
            {
                if (frameRms[f] >= threshold)
                {
                    isVoiced[f] = true;
                    // 前後 1 フレーム（20ms）を残して子音の立ち上がり・語尾切れを防ぐ
                    if (f > 0) isVoiced[f - 1] = true;
                    if (f + 1 < frameCount) isVoiced[f + 1] = true;
                }
            }

            int totalVoicedSamples = 0;
            for (int f = 0; f < frameCount; f++)
            {
                if (!isVoiced[f]) continue;
                int start = f * FrameSamples;
                totalVoicedSamples += Math.Min(FrameSamples, mono16k.Length - start);
            }

            if (totalVoicedSamples == 0)
            {
                return Array.Empty<float>();
            }

            // ほぼ全区間が有声ならコピーを省略
            if (totalVoicedSamples >= mono16k.Length * 0.92)
            {
                return mono16k;
            }

            var voiced = new float[totalVoicedSamples];
            int writeOffset = 0;
            for (int f = 0; f < frameCount; f++)
            {
                if (!isVoiced[f]) continue;
                int start = f * FrameSamples;
                int len = Math.Min(FrameSamples, mono16k.Length - start);
                Array.Copy(mono16k, start, voiced, writeOffset, len);
                writeOffset += len;
            }

            return voiced;
        }

        /// <summary>
        /// 発話チャンク単位のローカル RMS 音量正規化。
        /// 音声全体では大きな声の話者がいて正規化ゲインが抑えられた場合でも、
        /// 小声・遠い話者のチャンクを個別に持ち上げ、認識率と声紋抽出の安定性を向上させる。
        /// </summary>
        public static float[] NormalizeChunkLocally(float[] chunkSamples)
        {
            if (chunkSamples == null || chunkSamples.Length == 0) return chunkSamples ?? Array.Empty<float>();

            double sumSq = 0.0;
            float peak = 0.0f;
            for (int i = 0; i < chunkSamples.Length; i++)
            {
                float s = chunkSamples[i];
                sumSq += (double)s * s;
                float a = MathF.Abs(s);
                if (a > peak) peak = a;
            }

            float rms = (float)Math.Sqrt(sumSq / chunkSamples.Length);
            // 完全無音や既に十分な音量があるチャンクは変更せずそのまま返す
            if (rms < SilenceFloorRms || rms >= TargetRms * 0.65f)
            {
                return chunkSamples;
            }

            const float maxLocalGain = 3.5f;
            float gain = Math.Min(TargetRms / rms, maxLocalGain);
            if (peak > 1e-6f && peak * gain > 0.95f)
            {
                gain = Math.Min(gain, 0.95f / peak);
            }
            if (gain <= 1.05f)
            {
                return chunkSamples;
            }

            var boosted = new float[chunkSamples.Length];
            for (int i = 0; i < chunkSamples.Length; i++)
            {
                boosted[i] = Math.Clamp(chunkSamples[i] * gain, -0.98f, 0.98f);
            }
            return boosted;
        }
    }
}
