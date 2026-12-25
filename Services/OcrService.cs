using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.Media.Ocr;

namespace Caiqelle.Services
{
    public record OcrLineBox(string Text, System.Drawing.Rectangle Bounds);

    public class OcrService : IDisposable
    {
        public async Task<string> ExtractTextAsync(byte[] imageBytes)
        {
            var processedBytes = PreprocessImageForOcr(imageBytes);
            using var softwareBitmap = await ConvertBytesToSoftwareBitmapAsync(processedBytes);
            if (softwareBitmap == null) return string.Empty;

            var ocrEngine = GetOptimalOcrEngine();
            if (ocrEngine == null) return "OCR Engine initialization failed. Ensure language packs are installed.";

            var ocrResult = await ocrEngine.RecognizeAsync(softwareBitmap);
            var filteredLines = FilterNonTextLines(ocrResult, softwareBitmap);

            var sb = new StringBuilder();
            foreach (var line in filteredLines)
            {
                sb.AppendLine(BuildLineText(line.Words));
            }
            return NormalizeOcrText(sb.ToString().TrimEnd());
        }

        private OcrEngine? _cachedOcrEngine;
        private readonly object _engineLock = new();
        private SoftwareBitmap? _scaledOcrBitmap;
        private readonly object _scaleLock = new();
        private readonly SemaphoreSlim _ocrScaleSemaphore = new(1, 1);
        private int _disposedState = 0;
        private bool _disposed => Volatile.Read(ref _disposedState) != 0;
        private static readonly byte[] ThinTextGammaLut = BuildThinTextGammaLut();

        private OcrEngine? GetOrCreateOcrEngine()
        {
            if (_cachedOcrEngine != null) return _cachedOcrEngine;
            lock (_engineLock)
            {
                return _cachedOcrEngine ??= GetOptimalOcrEngine();
            }
        }

        private static byte[] BuildThinTextGammaLut()
        {
            var lut = new byte[256];
            for (int i = 0; i < 256; i++)
            {
                if (i >= 232)
                {
                    lut[i] = (byte)i;
                }
                else
                {
                    int v = (int)Math.Round(232.0 * Math.Pow(i / 232.0, 1.35));
                    lut[i] = (byte)Math.Clamp(v, 0, 232);
                }
            }
            return lut;
        }

        /// <summary>
        /// SoftwareBitmap を並列処理で高速拡大＆薄文字強調し、OCR 解析して元の座標系の行と矩形を返す
        /// </summary>
        public async Task<IReadOnlyList<OcrLineBox>> ExtractLinesWithBoundsAsync(SoftwareBitmap softwareBitmap)
        {
            if (softwareBitmap == null || _disposed)
                return Array.Empty<OcrLineBox>();

            var ocrEngine = GetOrCreateOcrEngine();
            if (ocrEngine == null)
                return Array.Empty<OcrLineBox>();

            await _ocrScaleSemaphore.WaitAsync();
            try
            {
                if (_disposed) return Array.Empty<OcrLineBox>();
                SoftwareBitmap targetBitmap = PrepareScaledSoftwareBitmap(softwareBitmap, 1.25f, out float actualScale);
                var ocrResult = await ocrEngine.RecognizeAsync(targetBitmap);
                return ConvertOcrResultToLines(ocrResult, targetBitmap, actualScale);
            }
            finally
            {
                _ocrScaleSemaphore.Release();
                TryDisposeScaledOcrBitmapIfDisposed();
            }
        }

        private unsafe SoftwareBitmap PrepareScaledSoftwareBitmap(SoftwareBitmap srcBitmap, float targetScale, out float actualScale)
        {
            actualScale = 1.0f;
            try
            {
                if (srcBitmap.BitmapPixelFormat != BitmapPixelFormat.Bgra8)
                {
                    return srcBitmap;
                }

                int srcW = srcBitmap.PixelWidth;
                int srcH = srcBitmap.PixelHeight;
                if (srcW <= 0 || srcH <= 0) return srcBitmap;

                float scale = targetScale;
                if (srcW * scale > 2560f)
                {
                    scale = Math.Max(1.0f, 2560f / srcW);
                }

                int dstW = Math.Max(1, (int)Math.Round(srcW * scale));
                int dstH = Math.Max(1, (int)Math.Round(srcH * scale));
                actualScale = (float)dstW / srcW;

                lock (_scaleLock)
                {
                    if (_scaledOcrBitmap == null || _scaledOcrBitmap.PixelWidth != dstW || _scaledOcrBitmap.PixelHeight != dstH)
                    {
                        _scaledOcrBitmap?.Dispose();
                        _scaledOcrBitmap = new SoftwareBitmap(BitmapPixelFormat.Bgra8, dstW, dstH, BitmapAlphaMode.Premultiplied);
                    }

                    using var srcBuffer = srcBitmap.LockBuffer(BitmapBufferAccessMode.Read);
                    using var srcRef = srcBuffer.CreateReference();
                    using var dstBuffer = _scaledOcrBitmap.LockBuffer(BitmapBufferAccessMode.Write);
                    using var dstRef = dstBuffer.CreateReference();

                    var srcAccess = WinRT.CastExtensions.As<IMemoryBufferByteAccess>(srcRef);
                    var dstAccess = WinRT.CastExtensions.As<IMemoryBufferByteAccess>(dstRef);
                    if (srcAccess == null || dstAccess == null)
                    {
                        actualScale = 1.0f;
                        return srcBitmap;
                    }

                    srcAccess.GetBuffer(out byte* srcData, out uint srcCapacity);
                    dstAccess.GetBuffer(out byte* dstData, out uint dstCapacity);

                    var srcPlane = srcBuffer.GetPlaneDescription(0);
                    var dstPlane = dstBuffer.GetPlaneDescription(0);
                    int srcStride = srcPlane.Stride;
                    int dstStride = dstPlane.Stride;
                    long srcRequired = (long)srcPlane.StartIndex + (long)(srcH - 1) * srcStride + srcW * 4L;
                    long dstRequired = (long)dstPlane.StartIndex + (long)(dstH - 1) * dstStride + dstW * 4L;
                    if (srcData == null || dstData == null ||
                        srcPlane.StartIndex < 0 || dstPlane.StartIndex < 0 ||
                        srcStride < srcW * 4 || dstStride < dstW * 4 ||
                        srcRequired > srcCapacity || dstRequired > dstCapacity)
                    {
                        actualScale = 1.0f;
                        return srcBitmap;
                    }

                    IntPtr srcBasePtr = (IntPtr)(srcData + srcPlane.StartIndex);
                    IntPtr dstBasePtr = (IntPtr)(dstData + dstPlane.StartIndex);
                    int maxSrcX = srcW - 1;
                    int maxSrcY = srcH - 1;
                    byte[] lut = ThinTextGammaLut;

                    // 行単位の並列バイリニア補間＋薄文字強調LUTで前処理時間を大幅短縮（並列数を制限して CPU スパイクを抑制）
                    var parallelOptions = new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 2, 4) };
                    Parallel.For(0, dstH, parallelOptions, y =>
                    {
                        byte* sBase = (byte*)srcBasePtr;
                        byte* dBase = (byte*)dstBasePtr;

                        float fy = (y + 0.5f) * srcH / dstH - 0.5f;
                        int y0 = (int)MathF.Floor(fy);
                        int wy = (int)((fy - y0) * 256.0f);
                        if (y0 < 0) { y0 = 0; wy = 0; }
                        else if (y0 > maxSrcY) { y0 = maxSrcY; wy = 0; }
                        int y1 = y0 < maxSrcY ? y0 + 1 : maxSrcY;
                        int invWy = 256 - wy;

                        byte* row0 = sBase + (long)y0 * srcStride;
                        byte* row1 = sBase + (long)y1 * srcStride;
                        byte* dstRow = dBase + (long)y * dstStride;

                        for (int x = 0; x < dstW; x++)
                        {
                            float fx = (x + 0.5f) * srcW / dstW - 0.5f;
                            int x0 = (int)MathF.Floor(fx);
                            int wx = (int)((fx - x0) * 256.0f);
                            if (x0 < 0) { x0 = 0; wx = 0; }
                            else if (x0 > maxSrcX) { x0 = maxSrcX; wx = 0; }
                            int x1 = x0 < maxSrcX ? x0 + 1 : maxSrcX;
                            int invWx = 256 - wx;

                            int off0 = x0 * 4;
                            int off1 = x1 * 4;
                            int w00 = invWx * invWy;
                            int w10 = wx * invWy;
                            int w01 = invWx * wy;
                            int w11 = wx * wy;

                            int b = (row0[off0] * w00 + row0[off1] * w10 + row1[off0] * w01 + row1[off1] * w11) >> 16;
                            int g = (row0[off0 + 1] * w00 + row0[off1 + 1] * w10 + row1[off0 + 1] * w01 + row1[off1 + 1] * w11) >> 16;
                            int r = (row0[off0 + 2] * w00 + row0[off1 + 2] * w10 + row1[off0 + 2] * w01 + row1[off1 + 2] * w11) >> 16;

                            int dstOff = x * 4;
                            dstRow[dstOff] = lut[b & 0xFF];
                            dstRow[dstOff + 1] = lut[g & 0xFF];
                            dstRow[dstOff + 2] = lut[r & 0xFF];
                            dstRow[dstOff + 3] = 0xFF;
                        }
                    });

                    return _scaledOcrBitmap;
                }
            }
            catch
            {
                actualScale = 1.0f;
                return srcBitmap;
            }
        }

        [System.Runtime.InteropServices.ComImport]
        [System.Runtime.InteropServices.Guid("5B0D3235-4DBA-4D44-865E-8F1D0E4FD04D")]
        [System.Runtime.InteropServices.InterfaceType(System.Runtime.InteropServices.ComInterfaceType.InterfaceIsIUnknown)]
        private unsafe interface IMemoryBufferByteAccess
        {
            void GetBuffer(out byte* buffer, out uint capacity);
        }

        /// <summary>
        /// 画像を拡大・コントラスト補正して OCR 解析し、元の画像座標系へ戻した行と座標矩形を返す
        /// </summary>
        public async Task<IReadOnlyList<OcrLineBox>> ExtractLinesWithBoundsAsync(byte[] imageBytes)
        {
            if (imageBytes == null || imageBytes.Length == 0)
                return Array.Empty<OcrLineBox>();

            const float ocrScale = 1.5f;
            byte[] preparedBytes = PreprocessImageForOcrWithScale(imageBytes, ocrScale, out float actualScale);

            using var softwareBitmap = await ConvertBytesToSoftwareBitmapAsync(preparedBytes);
            if (softwareBitmap == null)
                return Array.Empty<OcrLineBox>();

            var ocrEngine = GetOrCreateOcrEngine();
            if (ocrEngine == null)
                return Array.Empty<OcrLineBox>();

            var ocrResult = await ocrEngine.RecognizeAsync(softwareBitmap);
            return ConvertOcrResultToLines(ocrResult, softwareBitmap, actualScale);
        }

        private IReadOnlyList<OcrLineBox> ConvertOcrResultToLines(OcrResult ocrResult, SoftwareBitmap? sourceBitmap, float actualScale)
        {
            var filteredLines = FilterNonTextLines(ocrResult, sourceBitmap);
            var list = new List<OcrLineBox>(filteredLines.Count);

            foreach (var words in filteredLines)
            {
                if (words.Words.Count == 0) continue;

                double minX = double.MaxValue, minY = double.MaxValue;
                double maxR = double.MinValue, maxB = double.MinValue;
                foreach (var word in words.Words)
                {
                    var r = word.BoundingRect;
                    if (r.X < minX) minX = r.X;
                    if (r.Y < minY) minY = r.Y;
                    if (r.X + r.Width > maxR) maxR = r.X + r.Width;
                    if (r.Y + r.Height > maxB) maxB = r.Y + r.Height;
                }

                var rect = new System.Drawing.Rectangle(
                    (int)Math.Floor(minX / actualScale),
                    (int)Math.Floor(minY / actualScale),
                    Math.Max(1, (int)Math.Ceiling((maxR - minX) / actualScale)),
                    Math.Max(1, (int)Math.Ceiling((maxB - minY) / actualScale)));

                list.Add(new OcrLineBox(NormalizeOcrText(BuildLineText(words.Words)), rect));
            }

            return list;
        }

        private byte[] PreprocessImageForOcrWithScale(byte[] imageBytes, float targetScale, out float actualScale)
        {
            actualScale = 1.0f;
            try
            {
                using var ms = new System.IO.MemoryStream(imageBytes);
                using var original = new System.Drawing.Bitmap(ms);

                // メモリと速度のバランスを取りつつ小さい文字の認識率を上げるため最大 3600px 幅までに抑えて拡大
                float scale = targetScale;
                if (original.Width * scale > 3600)
                {
                    scale = Math.Max(1.0f, 3600f / original.Width);
                }

                int newWidth = Math.Max(1, (int)Math.Round(original.Width * scale));
                int newHeight = Math.Max(1, (int)Math.Round(original.Height * scale));
                actualScale = (float)newWidth / original.Width;

                using var resized = new System.Drawing.Bitmap(newWidth, newHeight, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                using var g = System.Drawing.Graphics.FromImage(resized);
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.HighQuality;
                g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;

                // 薄いグレーのプレースホルダー文字（「回答を入力」等）の認識率を上げつつ、9 や l の細部が潰れないよう適正倍率に調整
                float c = 1.25f;
                float t = (1.0f - c) / 2.0f;
                float rw = 0.3f * c;
                float gw = 0.59f * c;
                float bw = 0.11f * c;
                var cm = new System.Drawing.Imaging.ColorMatrix(new float[][]
                {
                    new float[] { rw, rw, rw, 0, 0 },
                    new float[] { gw, gw, gw, 0, 0 },
                    new float[] { bw, bw, bw, 0, 0 },
                    new float[] { 0,  0,  0,  1, 0 },
                    new float[] { t,  t,  t,  0, 1 }
                });
                using var ia = new System.Drawing.Imaging.ImageAttributes();
                ia.SetColorMatrix(cm);

                g.DrawImage(original, new System.Drawing.Rectangle(0, 0, newWidth, newHeight), 0, 0, original.Width, original.Height, System.Drawing.GraphicsUnit.Pixel, ia);

                using var outMs = new System.IO.MemoryStream();
                resized.Save(outMs, System.Drawing.Imaging.ImageFormat.Png);
                return outMs.ToArray();
            }
            catch
            {
                actualScale = 1.0f;
                return imageBytes;
            }
        }

        // 純粋な図形記号（行頭・行末・単独いずれでもピクセル一致時に除外対象）
        private static readonly HashSet<string> PureShapeSymbolTokens = new(StringComparer.Ordinal)
        {
            "Δ", "Λ",
            "○", "●", "◯", "◎", "〇", "□", "■", "△", "▲", "▽", "▼", "◁", "◀", "▷", "▶",
            "◇", "◆", "◈", "☆", "★", "⬠", "⬟", "⬡", "⬢", "⬣"
        };

        // 日本語の正当文字としても頻出するため、複数単語行では隣接単語との距離/高さ差も考慮して誤除外を防ぐ
        private static readonly HashSet<string> KanjiGraphicConfusableTokens = new(StringComparer.Ordinal)
        {
            "国", "口", "田", "日", "回", "目", "四", "品", "凸", "凹", "皿", "囲", "園", "図", "団", "ム"
        };

        // フォント文字としても頻出する英数字は、正円・正多角形に近い縦横比かつ図形ピクセル分布のときのみ除外する
        private static readonly HashSet<string> AsciiShapeConfusableTokens = new(StringComparer.Ordinal)
        {
            "O", "o", "0", "Q", "A", "V"
        };

        private sealed record FilteredOcrLine(IReadOnlyList<OcrWord> Words, double FirstWordX, double FirstWordY);

        private unsafe List<FilteredOcrLine> FilterNonTextLines(OcrResult ocrResult, SoftwareBitmap? sourceBitmap)
        {
            var result = new List<FilteredOcrLine>(ocrResult.Lines.Count);
            if (ocrResult.Lines.Count == 0) return result;

            var allHeights = new List<double>();
            foreach (var line in ocrResult.Lines)
            {
                foreach (var w in line.Words)
                {
                    if (w.BoundingRect.Height > 0) allHeights.Add(w.BoundingRect.Height);
                }
            }
            double medianHeight = 0;
            if (allHeights.Count >= 3)
            {
                allHeights.Sort();
                medianHeight = allHeights[allHeights.Count / 2];
            }

            bool hasBitmap = sourceBitmap != null && sourceBitmap.BitmapPixelFormat == BitmapPixelFormat.Bgra8;
            BitmapBuffer? buffer = null;
            Windows.Foundation.IMemoryBufferReference? reference = null;
            byte* basePtr = null;
            long baseValidBytes = 0;
            int stride = 0;
            int bmpW = 0;
            int bmpH = 0;

            try
            {
                if (hasBitmap)
                {
                    buffer = sourceBitmap!.LockBuffer(BitmapBufferAccessMode.Read);
                    reference = buffer.CreateReference();
                    var access = WinRT.CastExtensions.As<IMemoryBufferByteAccess>(reference);
                    if (access != null)
                    {
                        access.GetBuffer(out byte* data, out uint capacity);
                        var plane = buffer.GetPlaneDescription(0);
                        int w = sourceBitmap.PixelWidth;
                        int h = sourceBitmap.PixelHeight;
                        long requiredTotal = (long)plane.StartIndex + (long)(h - 1) * plane.Stride + w * 4L;
                        if (data != null && w > 0 && h > 0 &&
                            plane.StartIndex >= 0 && plane.Stride >= w * 4 &&
                            requiredTotal <= capacity)
                        {
                            basePtr = data + plane.StartIndex;
                            baseValidBytes = capacity - plane.StartIndex;
                            stride = plane.Stride;
                            bmpW = w;
                            bmpH = h;
                        }
                    }
                }

                foreach (var line in ocrResult.Lines)
                {
                    if (line.Words.Count == 0) continue;

                    if (line.Words.Count == 1)
                    {
                        if (ShouldDropGraphicWord(line.Words[0], adjacentWord: null, isStandaloneLine: true, medianHeight, basePtr, baseValidBytes, stride, bmpW, bmpH))
                        {
                            continue;
                        }

                        var firstRect = line.Words[0].BoundingRect;
                        result.Add(new FilteredOcrLine(line.Words, firstRect.X, firstRect.Y));
                        continue;
                    }

                    // 複数単語行では、行頭・行末にある図形アイコン（丸・ひし形・三角形・五角形・四角形等）の誤認識単語のみ除外する
                    int startIdx = 0;
                    int endIdx = line.Words.Count - 1;
                    while (startIdx < endIdx &&
                           ShouldDropGraphicWord(line.Words[startIdx], line.Words[startIdx + 1], isStandaloneLine: false, medianHeight, basePtr, baseValidBytes, stride, bmpW, bmpH))
                    {
                        startIdx++;
                    }
                    while (endIdx > startIdx &&
                           ShouldDropGraphicWord(line.Words[endIdx], line.Words[endIdx - 1], isStandaloneLine: false, medianHeight, basePtr, baseValidBytes, stride, bmpW, bmpH))
                    {
                        endIdx--;
                    }

                    if (startIdx == endIdx &&
                        ShouldDropGraphicWord(line.Words[startIdx], adjacentWord: null, isStandaloneLine: true, medianHeight, basePtr, baseValidBytes, stride, bmpW, bmpH))
                    {
                        continue;
                    }

                    if (startIdx > endIdx) continue;

                    IReadOnlyList<OcrWord> keptWords = (startIdx == 0 && endIdx == line.Words.Count - 1)
                        ? line.Words
                        : line.Words.Skip(startIdx).Take(endIdx - startIdx + 1).ToList();

                    var keptFirstRect = keptWords[0].BoundingRect;
                    result.Add(new FilteredOcrLine(keptWords, keptFirstRect.X, keptFirstRect.Y));
                }
            }
            finally
            {
                reference?.Dispose();
                buffer?.Dispose();
            }

            return result;
        }

        private static unsafe bool ShouldDropGraphicWord(
            OcrWord word,
            OcrWord? adjacentWord,
            bool isStandaloneLine,
            double medianHeight,
            byte* basePtr,
            long baseValidBytes,
            int stride,
            int bmpW,
            int bmpH)
        {
            string token = word.Text.Trim();
            if (string.IsNullOrEmpty(token)) return false;

            bool isPureShape = PureShapeSymbolTokens.Contains(token);
            bool isKanjiShape = !isPureShape && KanjiGraphicConfusableTokens.Contains(token);
            bool isAsciiShapeToken = !isPureShape && !isKanjiShape && AsciiShapeConfusableTokens.Contains(token);
            if (!isPureShape && !isKanjiShape && !isAsciiShapeToken) return false;

            var r = word.BoundingRect;
            if (isStandaloneLine)
            {
                if (medianHeight > 0 && r.Height > medianHeight * 2.5)
                {
                    return true;
                }
                if ((isPureShape || isKanjiShape) && r.Width > 0 && r.Height > 0)
                {
                    double aspect = r.Width / r.Height;
                    if (aspect > 4.5 || aspect < 0.22) return true;
                }
            }
            else if (isKanjiShape && adjacentWord != null)
            {
                // 「口座番号」「出口」「生年月日」「第1回」等の正当な日本語文字列の欠落を防ぐため、
                // 頻出漢字は隣接語と明確なアイコン間隔があるか、高さが大きく異なる場合のみ図形候補とする
                var adj = adjacentWord.BoundingRect;
                double gap = r.X < adj.X
                    ? adj.X - (r.X + r.Width)
                    : r.X - (adj.X + adj.Width);
                double heightRatio = adj.Height > 0 ? r.Height / adj.Height : 1.0;
                bool hasIconGap = gap >= Math.Max(4.0, r.Height * 0.35);
                bool hasDistinctHeight = heightRatio > 1.35 || heightRatio < 0.70;
                if (!hasIconGap && !hasDistinctHeight)
                {
                    return false;
                }
            }

            if (isAsciiShapeToken)
            {
                // 通常の英数字フォント（縦長）を誤って消さないよう、正円・正多角形に近い縦横比のみ対象にする
                if (r.Width <= 0 || r.Height <= 0) return false;
                double aspect = r.Width / r.Height;
                if (aspect < 0.85 || aspect > 1.20) return false;
            }

            if (basePtr != null && bmpW > 0 && bmpH > 0)
            {
                int rx = Math.Clamp((int)Math.Floor(r.X), 0, bmpW - 1);
                int ry = Math.Clamp((int)Math.Floor(r.Y), 0, bmpH - 1);
                int rw = Math.Clamp((int)Math.Ceiling(r.Width), 1, bmpW - rx);
                int rh = Math.Clamp((int)Math.Ceiling(r.Height), 1, bmpH - ry);
                long regionOffset = (long)ry * stride + rx * 4L;
                long requiredBytes = (long)(rh - 1) * stride + rw * 4L;
                if (regionOffset >= 0 && requiredBytes > 0 && requiredBytes <= int.MaxValue &&
                    regionOffset + requiredBytes <= baseValidBytes)
                {
                    byte* regionPtr = basePtr + regionOffset;
                    if (IsLikelyGraphicNoisePixels(new ReadOnlySpan<byte>(regionPtr, (int)requiredBytes), rw, rh, stride))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        /// <summary>
        /// 単語領域のBGRAピクセル分布から、文字ではなく中抜き枠線やベタ塗り図形（丸・ひし形・三角形・五角形・四角形等）である可能性が高いか判定する
        /// </summary>
        public static bool IsLikelyGraphicNoisePixels(ReadOnlySpan<byte> bgraPixels, int width, int height, int stride)
        {
            if (width < 10 || height < 10 || stride < width * 4) return false;
            long requiredLength = (long)(height - 1) * stride + width * 4L;
            if (bgraPixels.Length < requiredLength) return false;

            // 四隅の平均を背景色とみなす
            int bgB = 0, bgG = 0, bgR = 0;
            ReadOnlySpan<(int x, int y)> corners = stackalloc (int, int)[]
            {
                (0, 0), (width - 1, 0), (0, height - 1), (width - 1, height - 1)
            };
            foreach (var (cx, cy) in corners)
            {
                int off = cy * stride + cx * 4;
                bgB += bgraPixels[off];
                bgG += bgraPixels[off + 1];
                bgR += bgraPixels[off + 2];
            }
            bgB /= 4;
            bgG /= 4;
            bgR /= 4;

            int xMinCenter = width / 4;
            int xMaxCenter = width - width / 4;
            int yMinCenter = height / 4;
            int yMaxCenter = height - height / 4;

            int xMinCore = width / 3;
            int xMaxCore = width - width / 3;
            int yMinCore = height / 3;
            int yMaxCore = height - height / 3;

            int yMinUpperCore = height / 4;
            int yMaxUpperCore = height / 2;
            int yMinLowerCore = height / 2;
            int yMaxLowerCore = height - height / 4;

            int borderTotal = 0, borderFg = 0;
            int centerTotal = 0, centerFg = 0;
            int coreTotal = 0, coreFg = 0;
            int upperCoreTotal = 0, upperCoreFg = 0;
            int lowerCoreTotal = 0, lowerCoreFg = 0;

            for (int y = 0; y < height; y++)
            {
                int rowOff = y * stride;
                bool inYCenter = y >= yMinCenter && y < yMaxCenter;
                bool inYCore = y >= yMinCore && y < yMaxCore;
                bool inYUpperCore = y >= yMinUpperCore && y < yMaxUpperCore;
                bool inYLowerCore = y >= yMinLowerCore && y < yMaxLowerCore;
                for (int x = 0; x < width; x++)
                {
                    int off = rowOff + x * 4;
                    int diff = Math.Max(
                        Math.Abs(bgraPixels[off] - bgB),
                        Math.Max(Math.Abs(bgraPixels[off + 1] - bgG), Math.Abs(bgraPixels[off + 2] - bgR)));
                    bool isFg = diff > 35;

                    if (inYCenter && x >= xMinCenter && x < xMaxCenter)
                    {
                        centerTotal++;
                        if (isFg) centerFg++;
                    }
                    else
                    {
                        borderTotal++;
                        if (isFg) borderFg++;
                    }

                    if (inYCore && x >= xMinCore && x < xMaxCore)
                    {
                        coreTotal++;
                        if (isFg) coreFg++;
                    }

                    if (inYUpperCore && x >= xMinCore && x < xMaxCore)
                    {
                        upperCoreTotal++;
                        if (isFg) upperCoreFg++;
                    }

                    if (inYLowerCore && x >= xMinCore && x < xMaxCore)
                    {
                        lowerCoreTotal++;
                        if (isFg) lowerCoreFg++;
                    }
                }
            }

            if (centerTotal == 0 || borderTotal == 0 || coreTotal == 0) return false;
            double centerRatio = (double)centerFg / centerTotal;
            double borderRatio = (double)borderFg / borderTotal;
            double coreRatio = (double)coreFg / coreTotal;
            double upperCoreRatio = upperCoreTotal > 0 ? (double)upperCoreFg / upperCoreTotal : 1.0;
            double lowerCoreRatio = lowerCoreTotal > 0 ? (double)lowerCoreFg / lowerCoreTotal : 1.0;

            // 1. 中抜き図形（四角形・丸・ひし形・三角形△/▽・五角形など、外周に輪郭線があり内部が空）
            if (borderRatio >= 0.06 && centerRatio < 0.08) return true;
            if (borderRatio >= 0.06 && coreRatio < 0.05 && centerRatio < 0.14) return true;
            if (borderRatio >= 0.06 && (lowerCoreRatio < 0.05 || upperCoreRatio < 0.05) && centerRatio < 0.28) return true;

            // 2. ベタ塗り図形（丸・ひし形・三角形・五角形・四角形など、中心コアが高密度に塗りつぶされている）
            if (width >= 12 && height >= 12)
            {
                if (coreRatio >= 0.85 && centerRatio >= 0.60) return true;
                if (lowerCoreTotal > 0 && lowerCoreRatio >= 0.85 && centerRatio >= 0.55) return true;
                if (upperCoreTotal > 0 && upperCoreRatio >= 0.85 && centerRatio >= 0.55) return true;
            }

            return false;
        }

        private static readonly TimeSpan OcrRegexTimeout = TimeSpan.FromMilliseconds(100);

        private static readonly Regex FullwidthAtAdjacentAsciiRegex =
            new(@"(?<=[A-Za-z0-9._%+\-])＠|＠(?=[A-Za-z0-9._%+\-])", RegexOptions.Compiled, OcrRegexTimeout);

        private static readonly Regex NumericContextLToOneRegex =
            new(@"(?<=\d)[lI](?=[\d/:.\-%])|(?<=[\d/:.\-%])[lI](?=\d)|(?<=\d)[lI]\b|\bl(?=\d)", RegexOptions.Compiled, OcrRegexTimeout);

        private static readonly Regex AlphaWordOneToLRegex =
            new(@"\b[a-z]{2,}1[a-z]+\b|\b[a-z]+1[a-z]{2,}\b", RegexOptions.Compiled, OcrRegexTimeout);

        /// <summary>
        /// OCR 認識結果の記号（＠→@）および文脈に基づく 1/l 誤検知を安全に正規化する
        /// </summary>
        public static string NormalizeOcrText(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;

            string normalized = FullwidthAtAdjacentAsciiRegex.Replace(text, "@");
            normalized = NumericContextLToOneRegex.Replace(normalized, "1");
            normalized = AlphaWordOneToLRegex.Replace(normalized, m => m.Value.Replace('1', 'l'));
            return normalized;
        }

        private string BuildLineText(IReadOnlyList<OcrWord> words)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < words.Count; i++)
            {
                string word = words[i].Text;
                if (i > 0)
                {
                    string prevWord = words[i - 1].Text;
                    char lastCharOfPrev = prevWord.Length > 0 ? prevWord[^1] : ' ';
                    char firstCharOfCurrent = word.Length > 0 ? word[0] : ' ';

                    // 日本語などの全角文字同士・全角と半角の間はスペースを挿入しない
                    if (!IsAsianCharacter(lastCharOfPrev) && !IsAsianCharacter(firstCharOfCurrent))
                    {
                        sb.Append(' ');
                    }
                }
                sb.Append(word);
            }
            return sb.ToString();
        }

        private bool IsAsianCharacter(char c)
        {
            return (c >= 0x3040 && c <= 0x309F) || // Hiragana
                   (c >= 0x30A0 && c <= 0x30FF) || // Katakana
                   (c >= 0x4E00 && c <= 0x9FBF) || // Kanji (CJK)
                   (c >= 0xFF00 && c <= 0xFFEF);   // Fullwidth roman characters
        }

        private OcrEngine? GetOptimalOcrEngine()
        {
            var jpLanguage = new Windows.Globalization.Language("ja-JP");
            if (OcrEngine.IsLanguageSupported(jpLanguage))
            {
                return OcrEngine.TryCreateFromLanguage(jpLanguage);
            }
            return OcrEngine.TryCreateFromUserProfileLanguages();
        }

        public async Task<string> ExtractTableAsTsvAsync(byte[] imageBytes)
        {
            var processedBytes = PreprocessImageForOcr(imageBytes);
            using var softwareBitmap = await ConvertBytesToSoftwareBitmapAsync(processedBytes);
            if (softwareBitmap == null) return string.Empty;

            var ocrEngine = GetOptimalOcrEngine();
            if (ocrEngine == null) return "OCR Engine initialization failed.";

            var ocrResult = await ocrEngine.RecognizeAsync(softwareBitmap);
            var filteredLines = FilterNonTextLines(ocrResult, softwareBitmap);
            if (filteredLines.Count == 0) return string.Empty;

            // Group lines by Y coordinate to form rows
            var rowGroups = new List<List<FilteredOcrLine>>();
            var sortedLines = filteredLines.OrderBy(l => l.FirstWordY);

            foreach (var line in sortedLines)
            {
                if (line.Words.Count == 0) continue;
                double currentY = line.FirstWordY;
                
                bool added = false;
                foreach (var group in rowGroups)
                {
                    double groupAvgY = group.Average(l => l.FirstWordY);
                    // 15 pixels threshold for same row
                    if (Math.Abs(currentY - groupAvgY) < 15)
                    {
                        group.Add(line);
                        added = true;
                        break;
                    }
                }
                
                if (!added)
                {
                    rowGroups.Add(new List<FilteredOcrLine> { line });
                }
            }

            var sb = new StringBuilder();
            foreach (var group in rowGroups)
            {
                // Sort by X coordinate for columns
                var sortedRow = group.OrderBy(l => l.FirstWordX).ToList();
                sb.AppendLine(NormalizeOcrText(string.Join("\t", sortedRow.Select(l => BuildLineText(l.Words)))));
            }

            return sb.ToString().TrimEnd();
        }

        private byte[] PreprocessImageForOcr(byte[] imageBytes)
        {
            try
            {
                using var ms = new System.IO.MemoryStream(imageBytes);
                using var original = new System.Drawing.Bitmap(ms);

                // 認識精度向上のため最大 2 倍にリサイズ（超縦長・超横長の巨大画像による OOM を防ぐため長辺 3600px 上限）
                int maxDim = Math.Max(1, Math.Max(original.Width, original.Height));
                double scale = Math.Min(2.0, 3600.0 / maxDim);
                int newWidth = Math.Max(1, (int)Math.Round(original.Width * scale));
                int newHeight = Math.Max(1, (int)Math.Round(original.Height * scale));
                using var resized = new System.Drawing.Bitmap(newWidth, newHeight, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                using var g = System.Drawing.Graphics.FromImage(resized);
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                
                // グレースケール化およびコントラスト強調（文字潰れを抑えた適正値）
                float c = 1.25f; // コントラスト倍率
                float t = (1.0f - c) / 2.0f;
                float rw = 0.3f * c;
                float gw = 0.59f * c;
                float bw = 0.11f * c;
                
                var cm = new System.Drawing.Imaging.ColorMatrix(new float[][]
                {
                    new float[] { rw, rw, rw, 0, 0 },
                    new float[] { gw, gw, gw, 0, 0 },
                    new float[] { bw, bw, bw, 0, 0 },
                    new float[] { 0,  0,  0,  1, 0 },
                    new float[] { t,  t,  t,  0, 1 }
                });
                
                using var ia = new System.Drawing.Imaging.ImageAttributes();
                ia.SetColorMatrix(cm);
                
                g.DrawImage(original, new System.Drawing.Rectangle(0, 0, newWidth, newHeight), 0, 0, original.Width, original.Height, System.Drawing.GraphicsUnit.Pixel, ia);
                
                using var outMs = new System.IO.MemoryStream();
                resized.Save(outMs, System.Drawing.Imaging.ImageFormat.Png);
                return outMs.ToArray();
            }
            catch
            {
                // エラー時は元の画像をそのまま返す
                return imageBytes;
            }
        }

        private async Task<SoftwareBitmap?> ConvertBytesToSoftwareBitmapAsync(byte[] imageBytes)
        {
            try
            {
                using var stream = new InMemoryRandomAccessStream();
                using var writer = new DataWriter(stream.GetOutputStreamAt(0));
                writer.WriteBytes(imageBytes);
                await writer.StoreAsync();
                await stream.FlushAsync();
                stream.Seek(0);

                var decoder = await BitmapDecoder.CreateAsync(stream);
                // Preprocessing already scaled the image, so we just decode it normally
                return await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, new BitmapTransform(), ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage);
            }
            catch
            {
                return null;
            }
        }

        private void TryDisposeScaledOcrBitmapIfDisposed()
        {
            if (!_disposed) return;
            if (_ocrScaleSemaphore.Wait(0))
            {
                try
                {
                    lock (_scaleLock)
                    {
                        _scaledOcrBitmap?.Dispose();
                        _scaledOcrBitmap = null;
                    }
                }
                finally
                {
                    _ocrScaleSemaphore.Release();
                }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposedState, 1) != 0) return;
            TryDisposeScaledOcrBitmapIfDisposed();
        }
    }
}
