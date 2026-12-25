using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Caiqelle.Services.Audio
{
    /// <summary>
    /// ReazonSpeech k2-v2 Zipformer (INT8 / Apache 2.0) 日本語音声認識モデル、
    /// NVIDIA NeMo TitaNet Small 話者識別モデル (Apache 2.0)、および Silero VAD (MIT) の保存・ダウンロード・削除を管理するサービス。
    /// ・非圧縮ファイルを直接ダウンロードするため外部解凍ツールは不要。
    /// ・進捗通知を 100ms 間隔にスロットリングし、完全バックグラウンド実行することで UI フリーズを防止する。
    /// </summary>
    public sealed class SherpaModelManager
    {
        public const string ModelSubFolder = "reazonspeech-k2-v2";
        public const string ModelsReleaseBaseUrl = "https://github.com/WaterfallG1024/Caiqelle/releases/download/models-v1/";
        public const string AsrBaseDownloadUrl = ModelsReleaseBaseUrl;
        public const string SpeakerModelDownloadUrl = ModelsReleaseBaseUrl + SpeakerModelFileName;
        public const string SileroVadDownloadUrl = ModelsReleaseBaseUrl + SileroVadFileName;

        public const string EncoderFileName = "encoder-epoch-99-avg-1.int8.onnx";
        public const string DecoderFileName = "decoder-epoch-99-avg-1.int8.onnx";
        public const string JoinerFileName = "joiner-epoch-99-avg-1.int8.onnx";
        public const string TokensFileName = "tokens.txt";
        public const string SpeakerModelFileName = "nemo_en_titanet_small.onnx";
        public const string SileroVadFileName = "silero_vad.onnx";
        private const string LegacyAlibabaSpeakerFileName = "3dspeaker_speech_eres2net_base_sv_zh-cn_3dspeaker_16k.onnx";

        private const long MinEncoderBytes = 50L * 1024L * 1024L;
        private const long MinSpeakerModelBytes = 10L * 1024L * 1024L;
        private const long MinSileroVadBytes = 500L * 1024L;
        private const long ProgressReportIntervalMs = 100;

        private static readonly (string FileName, string Url, long MinValidBytes, double ProgressWeight)[] RequiredFiles =
        {
            (EncoderFileName,      AsrBaseDownloadUrl + EncoderFileName, MinEncoderBytes,      0.74),
            (DecoderFileName,      AsrBaseDownloadUrl + DecoderFileName, 100L * 1024L,         0.03),
            (JoinerFileName,       AsrBaseDownloadUrl + JoinerFileName,  100L * 1024L,         0.03),
            (TokensFileName,       AsrBaseDownloadUrl + TokensFileName,  1024L,                0.01),
            (SpeakerModelFileName, SpeakerModelDownloadUrl,              MinSpeakerModelBytes, 0.17),
            (SileroVadFileName,    SileroVadDownloadUrl,                 MinSileroVadBytes,    0.02)
        };

        private static readonly HttpClient SharedHttpClient = CreateHttpClient();

        private readonly string _modelsRootDirectory;
        private readonly string _modelDirectory;
        private readonly SemaphoreSlim _downloadLock = new(1, 1);

        public string ModelDirectory => _modelDirectory;
        public string EncoderPath => Path.Combine(_modelDirectory, EncoderFileName);
        public string DecoderPath => Path.Combine(_modelDirectory, DecoderFileName);
        public string JoinerPath => Path.Combine(_modelDirectory, JoinerFileName);
        public string TokensPath => Path.Combine(_modelDirectory, TokensFileName);
        public string SpeakerModelPath => Path.Combine(_modelDirectory, SpeakerModelFileName);
        public string SileroVadModelPath => Path.Combine(_modelDirectory, SileroVadFileName);
        public string HotwordsFilePath => Path.Combine(_modelDirectory, "hotwords.txt");

        [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
        public SherpaModelManager() : this(null)
        {
        }

        public SherpaModelManager(string? customModelsRootDirectory)
        {
            _modelsRootDirectory = string.IsNullOrWhiteSpace(customModelsRootDirectory)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Caiqelle", "models")
                : customModelsRootDirectory;
            _modelDirectory = Path.Combine(_modelsRootDirectory, ModelSubFolder);
        }

        /// <summary>ReazonSpeech + 3D-Speaker モデル一式がすべて揃っているか</summary>
        public bool IsModelDownloaded
        {
            get
            {
                try
                {
                    foreach (var (fileName, _, minBytes, _) in RequiredFiles)
                    {
                        string path = Path.Combine(_modelDirectory, fileName);
                        if (!File.Exists(path) || new FileInfo(path).Length < minBytes)
                        {
                            return false;
                        }
                    }
                    return true;
                }
                catch
                {
                    return false;
                }
            }
        }

        /// <summary>話者識別モデルが利用可能か</summary>
        public bool IsSpeakerModelDownloaded
        {
            get
            {
                try
                {
                    return File.Exists(SpeakerModelPath) && new FileInfo(SpeakerModelPath).Length >= MinSpeakerModelBytes;
                }
                catch
                {
                    return false;
                }
            }
        }

        /// <summary>Silero VAD モデルが利用可能か</summary>
        public bool IsSileroVadDownloaded
        {
            get
            {
                try
                {
                    return File.Exists(SileroVadModelPath) && new FileInfo(SileroVadModelPath).Length >= MinSileroVadBytes;
                }
                catch
                {
                    return false;
                }
            }
        }

        /// <summary>削除可能なモデルファイル（旧モデル残骸含む）が 1 つ以上存在するか</summary>
        public bool HasAnyDownloadedModel()
        {
            return IsModelDownloaded
                || GetDownloadedModelSizeBytes() > 0
                || Directory.Exists(Path.Combine(_modelsRootDirectory, "qwen3-asr-0.6b-int8"))
                || Directory.Exists(Path.Combine(_modelsRootDirectory, "parakeet-tdt-ctc-0.6b-ja-int8"))
                || Directory.Exists(Path.Combine(_modelsRootDirectory, "speaker"));
        }

        public long GetDownloadedModelSizeBytes()
        {
            try
            {
                if (!Directory.Exists(_modelDirectory)) return 0;
                long total = 0;
                foreach (var (fileName, _, _, _) in RequiredFiles)
                {
                    string path = Path.Combine(_modelDirectory, fileName);
                    if (File.Exists(path))
                    {
                        total += new FileInfo(path).Length;
                    }
                }
                return total;
            }
            catch
            {
                return 0;
            }
        }

        /// <summary>
        /// ダウンロード済みのモデルファイル一式（および旧 Qwen3 / Parakeet / Whisper 残骸）を削除する
        /// </summary>
        public bool DeleteModel()
        {
            try
            {
                bool deleted = false;
                foreach (string dir in new[]
                {
                    _modelDirectory,
                    Path.Combine(_modelsRootDirectory, "qwen3-asr-0.6b-int8"),
                    Path.Combine(_modelsRootDirectory, "parakeet-tdt-ctc-0.6b-ja-int8"),
                    Path.Combine(_modelsRootDirectory, "speaker")
                })
                {
                    if (Directory.Exists(dir))
                    {
                        Directory.Delete(dir, recursive: true);
                        deleted = true;
                    }
                }

                TryDeleteFile(Path.Combine(_modelsRootDirectory, "ggml-small-q5_1.bin"));
                TryDeleteFile(Path.Combine(_modelsRootDirectory, "ggml-large-v3-turbo-q5_0.bin"));
                return deleted;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// ReazonSpeech k2-v2 (INT8) および 3D-Speaker 声紋モデルを完全バックグラウンドで差分・アトミックダウンロードする
        /// </summary>
        public Task DownloadModelAsync(IProgress<double>? progress = null, CancellationToken cancellationToken = default)
        {
            return Task.Run(async () =>
            {
                await _downloadLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    Directory.CreateDirectory(_modelDirectory);
                    TryMigrateExistingSpeakerModel();

                    if (IsModelDownloaded)
                    {
                        progress?.Report(1.0);
                        return;
                    }

                    double baseProgress = 0.0;
                    long lastReportTick = 0;

                    void ReportThrottled(double value, bool force = false)
                    {
                        if (progress == null) return;
                        long now = Environment.TickCount64;
                        if (force || now - lastReportTick >= ProgressReportIntervalMs)
                        {
                            lastReportTick = now;
                            progress.Report(Math.Clamp(value, 0.0, 1.0));
                        }
                    }

                    foreach (var (fileName, url, minBytes, weight) in RequiredFiles)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        string targetPath = Path.Combine(_modelDirectory, fileName);

                        if (File.Exists(targetPath) && new FileInfo(targetPath).Length >= minBytes)
                        {
                            baseProgress += weight;
                            ReportThrottled(Math.Min(baseProgress, 0.99), force: true);
                            continue;
                        }

                        string tempPath = targetPath + ".tmp";
                        const int maxAttempts = 3;
                        for (int attempt = 1; attempt <= maxAttempts; attempt++)
                        {
                            TryDeleteFile(tempPath);
                            try
                            {
                                using var response = await SharedHttpClient
                                    .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                                    .ConfigureAwait(false);

                                if (!response.IsSuccessStatusCode)
                                {
                                    throw new HttpRequestException($"モデルのダウンロードに失敗しました ({fileName}: HTTP {(int)response.StatusCode})。インターネット接続をご確認ください。");
                                }

                                // HTTPS からのダウングレードリダイレクトを拒否する
                                var finalUri = response.RequestMessage?.RequestUri;
                                if (finalUri != null && !string.Equals(finalUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                                {
                                    throw new InvalidDataException($"安全でないプロトコルへのリダイレクトが検出されました ({fileName})。");
                                }

                                long maxAllowedBytes = fileName == EncoderFileName ? 300L * 1024L * 1024L : 100L * 1024L * 1024L;
                                long totalBytes = response.Content.Headers.ContentLength ?? -1L;
                                if (totalBytes > maxAllowedBytes)
                                {
                                    throw new InvalidDataException($"ファイルサイズが上限を超えています ({fileName}: {totalBytes:N0} bytes)。");
                                }
                                await using var remoteStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                                await using (var localStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 131072, useAsync: true))
                                {
                                    byte[] buffer = new byte[131072];
                                    long totalRead = 0;
                                    int bytesRead;
                                    while ((bytesRead = await remoteStream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false)) > 0)
                                    {
                                        totalRead += bytesRead;
                                        if (totalRead > maxAllowedBytes)
                                        {
                                            throw new InvalidDataException($"ダウンロードサイズが上限を超過しました ({fileName})。");
                                        }
                                        await localStream.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken).ConfigureAwait(false);
                                        if (totalBytes > 0)
                                        {
                                            double fileRatio = Math.Clamp((double)totalRead / totalBytes, 0.0, 1.0);
                                            ReportThrottled(Math.Min(baseProgress + fileRatio * weight, 0.99));
                                        }
                                    }

                                    // Content-Length が不明（チャンク転送）のまま途中切断されるリスクを抑止する
                                    if (totalRead < minBytes || (totalBytes > 0 && totalRead != totalBytes) || (totalBytes <= 0 && fileName != TokensFileName))
                                    {
                                        throw new InvalidDataException($"ダウンロードされたファイルが不完全です ({fileName}: {totalRead:N0} / {totalBytes:N0} bytes)。");
                                    }
                                }

                                await MoveFileWithRetryAsync(tempPath, targetPath, cancellationToken).ConfigureAwait(false);
                                baseProgress += weight;
                                ReportThrottled(Math.Min(baseProgress, 0.99), force: true);
                                break;
                            }
                            catch (Exception) when (attempt < maxAttempts && !cancellationToken.IsCancellationRequested)
                            {
                                TryDeleteFile(tempPath);
                                await Task.Delay(TimeSpan.FromSeconds(attempt * 2), cancellationToken).ConfigureAwait(false);
                            }
                            finally
                            {
                                TryDeleteFile(tempPath);
                            }
                        }
                    }

                    // 不要な旧モデルフォルダが残っていれば自動整理
                    TryDeleteDirectory(Path.Combine(_modelsRootDirectory, "qwen3-asr-0.6b-int8"));
                    TryDeleteDirectory(Path.Combine(_modelsRootDirectory, "parakeet-tdt-ctc-0.6b-ja-int8"));
                    TryDeleteDirectory(Path.Combine(_modelsRootDirectory, "speaker"));

                    ReportThrottled(1.0, force: true);
                }
                finally
                {
                    _downloadLock.Release();
                }
            }, cancellationToken);
        }

        private void TryMigrateExistingSpeakerModel()
        {
            // 旧 3D-Speaker モデルファイルが残っている場合は自動削除する
            TryDeleteFile(Path.Combine(_modelDirectory, LegacyAlibabaSpeakerFileName));
            TryDeleteFile(Path.Combine(_modelsRootDirectory, "speaker", LegacyAlibabaSpeakerFileName));
        }

        private static async Task MoveFileWithRetryAsync(string sourcePath, string destPath, CancellationToken cancellationToken)
        {
            const int maxAttempts = 5;
            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                try
                {
                    File.Move(sourcePath, destPath, overwrite: true);
                    return;
                }
                catch (IOException) when (attempt < maxAttempts)
                {
                    await Task.Delay(250 * attempt, cancellationToken).ConfigureAwait(false);
                }
            }
            File.Move(sourcePath, destPath, overwrite: true);
        }

        private static HttpClient CreateHttpClient()
        {
            var client = new HttpClient
            {
                Timeout = TimeSpan.FromMinutes(15)
            };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Caiqelle/0.4.0");
            return client;
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch { }
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
            }
            catch { }
        }
    }
}
