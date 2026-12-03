using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SeewoInkBoard.Services;

/// <summary>
/// 文档扫描增强算法（类扫描全能王效果）：
/// 自适应背景漂白 + 暗部文字加深 + 对比度拉伸 + 轻度锐化，让昏暗偏黄的作业/试卷照片瞬间清晰透亮
/// </summary>
public static class DocumentScanEnhancer
{
    public static BitmapSource Enhance(BitmapSource source)
    {
        FormatConvertedBitmap bgra = source.Format == PixelFormats.Bgra32
            ? new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0)
            : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);

        int w = bgra.PixelWidth;
        int h = bgra.PixelHeight;
        int stride = w * 4;
        byte[] src = new byte[h * stride];
        bgra.CopyPixels(src, stride, 0);

        // 1. 构建低分辨率光照背景估计图（32x32 网格局部最大亮度，用于消除灯光阴影与发黄纸底）
        int gridW = Math.Clamp(w / 48, 8, 48);
        int gridH = Math.Clamp(h / 48, 8, 48);
        float[] bgR = new float[gridW * gridH];
        float[] bgG = new float[gridW * gridH];
        float[] bgB = new float[gridW * gridH];

        int cellW = Math.Max(1, w / gridW);
        int cellH = Math.Max(1, h / gridH);

        for (int gy = 0; gy < gridH; gy++)
        {
            int y0 = gy * cellH;
            int y1 = gy == gridH - 1 ? h : Math.Min(h, y0 + cellH);
            for (int gx = 0; gx < gridW; gx++)
            {
                int x0 = gx * cellW;
                int x1 = gx == gridW - 1 ? w : Math.Min(w, x0 + cellW);

                // 取该区块内高亮度像素均值作为局部纸张底色（抗噪点）
                int stepX = Math.Max(1, (x1 - x0) / 8);
                int stepY = Math.Max(1, (y1 - y0) / 8);
                float maxLuma = 0;
                float bestR = 220, bestG = 220, bestB = 220;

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
                        if (luma > maxLuma)
                        {
                            maxLuma = luma;
                            bestR = r;
                            bestG = g;
                            bestB = b;
                        }
                    }
                }

                int gi = gy * gridW + gx;
                bgR[gi] = Math.Max(95f, bestR);
                bgG[gi] = Math.Max(95f, bestG);
                bgB[gi] = Math.Max(95f, bestB);
            }
        }

        // 2. 逐像素白平衡归一化 + S型文字对比度增强（保留彩色批注与红笔痕迹！）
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
                float nb = src[idx] / lb;
                float ng = src[idx + 1] / lg;
                float nr = src[idx + 2] / lr;

                // 纸底漂白 + 文字加深曲线：>0.86 快速趋近纯白，<0.70 加深字迹
                nb = ApplyScanCurve(nb);
                ng = ApplyScanCurve(ng);
                nr = ApplyScanCurve(nr);

                dst[idx] = (byte)Math.Clamp((int)(nb * 255f), 0, 255);
                dst[idx + 1] = (byte)Math.Clamp((int)(ng * 255f), 0, 255);
                dst[idx + 2] = (byte)Math.Clamp((int)(nr * 255f), 0, 255);
                dst[idx + 3] = 255;
            }
        }

        // 3. 轻度 3x3 锐化，让印刷字与手写字边缘更清晰
        byte[] sharp = new byte[dst.Length];
        Buffer.BlockCopy(dst, 0, sharp, 0, dst.Length);
        const float amount = 0.35f;
        for (int y = 1; y < h - 1; y++)
        {
            int row = y * stride;
            for (int x = 1; x < w - 1; x++)
            {
                int idx = row + x * 4;
                for (int c = 0; c < 3; c++)
                {
                    int center = dst[idx + c];
                    int avg = (dst[idx - 4 + c] + dst[idx + 4 + c] + dst[idx - stride + c] + dst[idx + stride + c]) >> 2;
                    int val = (int)(center + (center - avg) * amount);
                    sharp[idx + c] = (byte)Math.Clamp(val, 0, 255);
                }
            }
        }

        var wb = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgra32, null);
        wb.WritePixels(new Int32Rect(0, 0, w, h), sharp, stride, 0);
        wb.Freeze();
        return wb;
    }

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;

    private static float ApplyScanCurve(float v)
    {
        if (v >= 0.87f) return 1.0f;
        if (v <= 0.14f) return 0.0f;
        float t = (v - 0.14f) / (0.87f - 0.14f);
        // Gamma 1.38 加深墨迹、提亮纸面
        return MathF.Pow(t, 1.38f);
    }
}
