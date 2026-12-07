using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Caiqelle.Services.Audio
{
    /// <summary>
    /// ローカル Whisper 音声認識モデル（ggml-small-q5_1.bin）の保存・ダウンロード・削除を管理するサービス。
    /// GitHub Releases（models-v1 タグ）から安全にストリーミング取得し、%LOCALAPPDATA%\Caiqelle\models\ へ保存する。
    /// </summary>
    public sealed class WhisperModelManager
    {
        public const string ModelFileName = "ggml-small-q5_1.bin";
        public const string ModelDownloadUrl = "https://github.com/WaterfallG1024/Caiqelle/releases/download/models-v1/ggml-small-q5_1.bin";
        public const long MinimumValidModelBytes = 50L * 1024L * 1024L; // 破損・HTMLエラーページ誤保存を弾く下限（50MB）

        private static readonly HttpClient SharedHttpClient = CreateHttpClient();

        private readonly string _modelsDirectory;
        private readonly SemaphoreSlim _downloadLock = new(1, 1);

        public string ModelsDirectory => _modelsDirectory;
        public string ModelFilePath => Path.Combine(_modelsDirectory, ModelFileName);

        [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
        public WhisperModelManager() : this(null)
        {
        }

        public WhisperModelManager(string? customModelsDirectory)
        {
            _modelsDirectory = string.IsNullOrWhiteSpace(customModelsDirectory)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Caiqelle", "models")
                : customModelsDirectory;
        }

        public bool IsModelDownloaded
        {
            get
            {
                try
                {
                    if (!File.Exists(ModelFilePath)) return false;
                    return new FileInfo(ModelFilePath).Length >= MinimumValidModelBytes;
                }
                catch
                {
                    return false;
                }
            }
        }

        public long GetDownloadedModelSizeBytes()
        {
            try
            {
                if (!File.Exists(ModelFilePath)) return 0;
                return new FileInfo(ModelFilePath).Length;
            }
            catch
            {
                return 0;
            }
        }

        /// <summary>
        /// ダウンロード済みモデルファイルを削除する
        /// </summary>
        public bool DeleteModel()
        {
            try
            {
                bool deleted = false;
                if (File.Exists(ModelFilePath))
                {
                    File.Delete(ModelFilePath);
                    deleted = true;
                }

                string tempPath = ModelFilePath + ".tmp";
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
                return deleted;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// GitHub Releases（models-v1）から高精度モデルをアトミックにダウンロードする
        /// </summary>
        public async Task DownloadModelAsync(IProgress<double>? progress = null, CancellationToken cancellationToken = default)
        {
            await _downloadLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (IsModelDownloaded)
                {
                    progress?.Report(1.0);
                    return;
                }

                Directory.CreateDirectory(_modelsDirectory);
                string tempPath = ModelFilePath + ".tmp";
                TryDeleteFile(tempPath);

                try
                {
                    using var response = await SharedHttpClient
                        .GetAsync(ModelDownloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                        .ConfigureAwait(false);

                    if (!response.IsSuccessStatusCode)
                    {
                        throw new HttpRequestException($"モデルのダウンロードに失敗しました (HTTP {(int)response.StatusCode})。GitHub Releases の models-v1 に {ModelFileName} が公開されているかご確認ください。");
                    }

                    long totalBytes = response.Content.Headers.ContentLength ?? -1L;
                    await using var remoteStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                    await using (var localStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                    {
                        byte[] buffer = new byte[81920];
                        long totalRead = 0;
                        int bytesRead;
                        while ((bytesRead = await remoteStream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false)) > 0)
                        {
                            await localStream.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken).ConfigureAwait(false);
                            totalRead += bytesRead;
                            if (totalBytes > 0)
                            {
                                progress?.Report(Math.Clamp((double)totalRead / totalBytes, 0.0, 0.99));
                            }
                        }

                        if (totalRead < MinimumValidModelBytes)
                        {
                            throw new InvalidDataException($"ダウンロードされたモデルサイズが小さすぎます ({totalRead:N0} bytes)。リリースファイルをご確認ください。");
                        }
                    }

                    File.Move(tempPath, ModelFilePath, overwrite: true);
                    progress?.Report(1.0);
                }
                catch
                {
                    TryDeleteFile(tempPath);
                    throw;
                }
            }
            finally
            {
                _downloadLock.Release();
            }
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
    }
}
