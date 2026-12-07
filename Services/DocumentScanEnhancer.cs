using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SeewoInkBoard.Services;

/// <summary>
/// 高级文档扫描增强算法（对标扫描全能王 / Office Lens）：
/// 1. 90 分位局部光照背景估计 + 双轮 3x3 空间平滑，彻底消除灯光阴影、发黄纸底与块状接缝
/// 2. 色彩保真光照归一化：纸底纯净漂白为 #FFFFFF，同时完整保留红笔/蓝笔批注鲜艳度
/// 3. 亮度驱动 S 型文字加深 + 阈值边缘感知 Unsharp Mask 锐化（白纸底零噪点，印刷/手写字迹锐利清晰）
/// </summary>
public static class DocumentScanEnhancer
{
    public static BitmapSource Enhance(BitmapSource source)
    {
        FormatConvertedBitmap bgra = new(source, PixelFormats.Bgra32, null, 0);
        int w = bgra.PixelWidth;
        int h = bgra.PixelHeight;
        if (w < 4 || h < 4)
            return source;

        int stride = w * 4;
        byte[] src = new byte[h * stride];
        bgra.CopyPixels(src, stride, 0);

        // 1. 构建自适应光照估计网格（取每格第 90 分位亮度样本均值，抗反光高光噪点与大块暗字干扰）
        int gridW = Math.Clamp(w / 44, 10, 44);
        int gridH = Math.Clamp(h / 44, 10, 44);
        int gridLen = gridW * gridH;
        float[] bgR = new float[gridLen];
        float[] bgG = new float[gridLen];
        float[] bgB = new float[gridLen];

        int cellW = Math.Max(1, w / gridW);
        int cellH = Math.Max(1, h / gridH);
        var sampleLuma = new List<(float luma, float r, float g, float b)>(64);

        for (int gy = 0; gy < gridH; gy++)
        {
            int y0 = gy * cellH;
            int y1 = gy == gridH - 1 ? h : Math.Min(h, y0 + cellH);
            for (int gx = 0; gx < gridW; gx++)
            {
                int x0 = gx * cellW;
                int x1 = gx == gridW - 1 ? w : Math.Min(w, x0 + cellW);

                sampleLuma.Clear();
                int stepX = Math.Max(1, (x1 - x0) / 7);
                int stepY = Math.Max(1, (y1 - y0) / 7);

                for (int y = y0; y < y1; y += stepY)
                {
                    int row = y * stride;
                    for (int x = x0; x < x1; x += stepX)
                    {
                        int idx = row + x * 4;
                        float b = src[idx];
                        float g = src[idx + 1];
                        float r = src[idx + 2];
                        float luma = 0.299f * r + 0.587f * g + 0.114f * b;
                        sampleLuma.Add((luma, r, g, b));
                    }
                }

                int gi = gy * gridW + gx;
                if (sampleLuma.Count == 0)
                {
                    bgR[gi] = bgG[gi] = bgB[gi] = 225f;
                    continue;
                }

                sampleLuma.Sort((a, b) => a.luma.CompareTo(b.luma));
                // 取 80%~95% 区间均值作为局部纸张底色（既过滤 99% 镜面反光，也过滤深色字迹）
                int pStart = (int)(sampleLuma.Count * 0.78);
                int pEnd = Math.Max(pStart + 1, (int)(sampleLuma.Count * 0.96));
                float sumR = 0, sumG = 0, sumB = 0;
                int cnt = 0;
                for (int k = pStart; k < pEnd && k < sampleLuma.Count; k++)
                {
                    sumR += sampleLuma[k].r;
                    sumG += sampleLuma[k].g;
                    sumB += sampleLuma[k].b;
                    cnt++;
                }

                bgR[gi] = Math.Max(75f, sumR / Math.Max(1, cnt));
                bgG[gi] = Math.Max(75f, sumG / Math.Max(1, cnt));
                bgB[gi] = Math.Max(75f, sumB / Math.Max(1, cnt));
            }
        }

        // 对光照场做 2 轮 3x3 空间平滑，彻底消除区块接缝
        SmoothGrid(bgR, gridW, gridH, passes: 2);
        SmoothGrid(bgG, gridW, gridH, passes: 2);
        SmoothGrid(bgB, gridW, gridH, passes: 2);

        // 2. 色彩保真光照归一化 + 纸底漂白 + 文字加深
        byte[] dst = new byte[src.Length];
        for (int y = 0; y < h; y++)
        {
            float fy = (y / (float)Math.Max(1, h - 1)) * (gridH - 1);
            int gy0 = Math.Clamp((int)fy, 0, gridH - 1);
            int gy1 = Math.Min(gridH - 1, gy0 + 1);
            float ty = fy - gy0;

            int row = y * stride;
            for (int x = 0; x < w; x++)
            {
                float fx = (x / (float)Math.Max(1, w - 1)) * (gridW - 1);
                int gx0 = Math.Clamp((int)fx, 0, gridW - 1);
                int gx1 = Math.Min(gridW - 1, gx0 + 1);
                float tx = fx - gx0;

                int i00 = gy0 * gridW + gx0;
                int i10 = gy0 * gridW + gx1;
                int i01 = gy1 * gridW + gx0;
                int i11 = gy1 * gridW + gx1;

                float lr = Lerp(Lerp(bgR[i00], bgR[i10], tx), Lerp(bgR[i01], bgR[i11], tx), ty);
                float lg = Lerp(Lerp(bgG[i00], bgG[i10], tx), Lerp(bgG[i01], bgG[i11], tx), ty);
                float lb = Lerp(Lerp(bgB[i00], bgB[i10], tx), Lerp(bgB[i01], bgB[i11], tx), ty);

                int idx = row + x * 4;
                float nb = Math.Clamp(src[idx] / lb, 0f, 1.15f);
                float ng = Math.Clamp(src[idx + 1] / lg, 0f, 1.15f);
                float nr = Math.Clamp(src[idx + 2] / lr, 0f, 1.15f);

                float luma = 0.299f * nr + 0.587f * ng + 0.114f * nb;
                float maxC = MathF.Max(nr, MathF.Max(ng, nb));
                float minC = MathF.Min(nr, MathF.Min(ng, nb));
                float chroma = maxC - minC;

                // 纸底漂白判定：高亮度且低饱和度区域平滑过渡到纯白，彻底去除灰底与暗角
                if (luma >= 0.86f && chroma < 0.14f)
                {
                    dst[idx] = 255;
                    dst[idx + 1] = 255;
                    dst[idx + 2] = 255;
                    dst[idx + 3] = 255;
                    continue;
                }

                // 亮度 S 型曲线增强文字黑度，同时对彩色笔迹保留并适度提纯饱和度
                float targetLuma = ApplyScanLuminanceCurve(luma);
                float scale = luma > 0.002f ? (targetLuma / luma) : 0f;

                float outR = nr * scale;
                float outG = ng * scale;
                float outB = nb * scale;

                if (chroma > 0.08f)
                {
                    // 保留红/蓝/绿批注色彩鲜艳度
                    float satBoost = 1.22f;
                    outR = targetLuma + (outR - targetLuma) * satBoost;
                    outG = targetLuma + (outG - targetLuma) * satBoost;
                    outB = targetLuma + (outB - targetLuma) * satBoost;
                }

                dst[idx] = (byte)Math.Clamp((int)(outB * 255f + 0.5f), 0, 255);
                dst[idx + 1] = (byte)Math.Clamp((int)(outG * 255f + 0.5f), 0, 255);
                dst[idx + 2] = (byte)Math.Clamp((int)(outR * 255f + 0.5f), 0, 255);
                dst[idx + 3] = 255;
            }
        }

        // 3. 阈值边缘感知 Unsharp Mask 锐化（平坦白纸区不引入噪点，字迹边缘清晰锐利）
        byte[] sharp = new byte[dst.Length];
        Buffer.BlockCopy(dst, 0, sharp, 0, dst.Length);
        const float amount = 0.48f;
        const int edgeThreshold = 7;

        for (int y = 1; y < h - 1; y++)
        {
            int row = y * stride;
            for (int x = 1; x < w - 1; x++)
            {
                int idx = row + x * 4;
                for (int c = 0; c < 3; c++)
                {
                    int center = dst[idx + c];
                    int blur = (
                        dst[idx - stride - 4 + c] + (dst[idx - stride + c] << 1) + dst[idx - stride + 4 + c] +
                        (dst[idx - 4 + c] << 1) + (center << 2) + (dst[idx + 4 + c] << 1) +
                        dst[idx + stride - 4 + c] + (dst[idx + stride + c] << 1) + dst[idx + stride + 4 + c]
                    ) >> 4;

                    int diff = center - blur;
                    if (Math.Abs(diff) >= edgeThreshold)
                    {
                        int val = (int)(center + diff * amount);
                        sharp[idx + c] = (byte)Math.Clamp(val, 0, 255);
                    }
                }
            }
        }

        var wb = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgra32, null);
        wb.WritePixels(new Int32Rect(0, 0, w, h), sharp, stride, 0);
        wb.Freeze();
        return wb;
    }

    private static void SmoothGrid(float[] grid, int gw, int gh, int passes)
    {
        float[] tmp = new float[grid.Length];
        for (int p = 0; p < passes; p++)
        {
            for (int y = 0; y < gh; y++)
            {
                for (int x = 0; x < gw; x++)
                {
                    float sum = 0;
                    float wSum = 0;
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        int ny = Math.Clamp(y + dy, 0, gh - 1);
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int nx = Math.Clamp(x + dx, 0, gw - 1);
                            float wt = (dx == 0 && dy == 0) ? 4f : (dx == 0 || dy == 0 ? 2f : 1f);
                            sum += grid[ny * gw + nx] * wt;
                            wSum += wt;
                        }
                    }
                    tmp[y * gw + x] = sum / wSum;
                }
            }
            Array.Copy(tmp, grid, grid.Length);
        }
    }

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;

    private static float ApplyScanLuminanceCurve(float luma)
    {
        if (luma >= 0.86f) return 1.0f;
        if (luma <= 0.16f) return 0.0f;
        float t = (luma - 0.16f) / (0.86f - 0.16f);
        // 柔和 S 型 + 暗部字迹加深（让铅笔/圆珠笔字迹清晰沉稳，浅灰纸纹自然提亮）
        float s = t * t * (3f - 2f * t);
        return Math.Clamp(0.45f * MathF.Pow(t, 1.35f) + 0.55f * s, 0f, 1f);
    }
}
