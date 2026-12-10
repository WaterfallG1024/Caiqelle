using System;
using System.Collections.Generic;
using System.IO;
using SherpaOnnx;

namespace Caiqelle.Services.Audio
{
    /// <summary>
    /// Sherpa-ONNX 組み込みの Silero VAD (ONNX / MIT) を用いて高精度な発話区間抽出を行うヘルパー。
    /// ・環境ノイズやキーボード打鍵音を正確に除外し、無駄な ASR 推論を減らすことで精度向上と省 CPU を両立する。
    /// ・モデル未配置時や初期化失敗時は呼び出し側で従来のエネルギー VAD へ安全にフォールバックできる。
    /// </summary>
    public static class SherpaVadSegmenter
    {
        private const int VadWindowSize = 512; // 32ms @ 16kHz（Silero VAD 推奨窓長）

        /// <summary>
        /// 16kHz Mono 音声から Silero VAD で発話区間（SpeechChunk 列）を抽出する。
        /// 失敗時は null を返す。
        /// </summary>
        public static IReadOnlyList<SpeechChunk>? TryExtractSpeechChunks(
            string sileroVadModelPath,
            float[] mono16k,
            float threshold = 0.45f,
            float minSilenceDuration = 0.45f,
            float minSpeechDuration = 0.25f,
            float maxSpeechDuration = 12.0f)
        {
            if (string.IsNullOrWhiteSpace(sileroVadModelPath) || !File.Exists(sileroVadModelPath))
            {
                return null;
            }

            if (mono16k == null || mono16k.Length == 0)
            {
                return Array.Empty<SpeechChunk>();
            }

            try
            {
                var config = new VadModelConfig
                {
                    SileroVad = new SileroVadModelConfig
                    {
                        Model = sileroVadModelPath,
                        Threshold = threshold,
                        MinSilenceDuration = minSilenceDuration,
                        MinSpeechDuration = minSpeechDuration,
                        WindowSize = VadWindowSize,
                        MaxSpeechDuration = maxSpeechDuration
                    },
                    SampleRate = AudioTranscriptionPreprocessor.WhisperSampleRate,
                    NumThreads = 1,
                    Provider = "cpu",
                    Debug = 0
                };

                using var vad = new VoiceActivityDetector(config, bufferSizeInSeconds: 30.0f);
                var chunks = new List<SpeechChunk>();

                var window = new float[VadWindowSize];
                int offset = 0;
                while (offset < mono16k.Length)
                {
                    int count = Math.Min(VadWindowSize, mono16k.Length - offset);
                    Array.Clear(window, 0, VadWindowSize);
                    Array.Copy(mono16k, offset, window, 0, count);
                    vad.AcceptWaveform(window);
                    offset += VadWindowSize;

                    DrainVadSegments(vad, chunks);
                }

                vad.Flush();
                DrainVadSegments(vad, chunks);

                return chunks;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[SherpaVadSegmenter] Silero VAD failed, falling back to energy VAD: {ex.Message}");
                return null;
            }
        }

        private static void DrainVadSegments(VoiceActivityDetector vad, List<SpeechChunk> chunks)
        {
            while (!vad.IsEmpty())
            {
                var seg = vad.Front();
                if (seg != null && seg.Samples != null && seg.Samples.Length > 0)
                {
                    var startOffset = TimeSpan.FromSeconds((double)seg.Start / AudioTranscriptionPreprocessor.WhisperSampleRate);
                    chunks.Add(new SpeechChunk(startOffset, seg.Samples));
                }
                vad.Pop();
            }
        }
    }
}
