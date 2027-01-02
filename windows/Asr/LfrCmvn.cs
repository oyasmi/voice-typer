using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using VoiceTyper.Support;

namespace VoiceTyper.Asr;

/// <summary>
/// <c>am.mvn</c> 里的均值/方差，用于 CMVN 归一化。文件格式（Kaldi nnet1 风格）：
/// <c>&lt;AddShift&gt; ... \n &lt;LearnRateCoef&gt; 0 [ mean0 mean1 ... ] \n &lt;Rescale&gt; ... \n &lt;LearnRateCoef&gt; 0 [ var0 var1 ... ]</c>
/// 均值/方差数组各自单独占一整行。解析逻辑对齐 <c>funasr_onnx.utils.frontend.WavFrontend.load_cmvn</c>。
/// </summary>
internal sealed class CmvnStats
{
    public required float[] Means { get; init; }
    public required float[] Vars { get; init; }

    public static CmvnStats Parse(string path)
    {
        var lines = File.ReadAllLines(path);
        float[]? means = null;
        float[]? vars = null;

        for (int i = 0; i < lines.Length; i++)
        {
            var tokens = lines[i].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0 || i + 1 >= lines.Length) continue;
            var first = tokens[0];
            var next = lines[i + 1].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (next.Length <= 4 || next[0] != "<LearnRateCoef>") continue;

            var values = next[3..^1]
                .Select(s => float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? (float?)v : null)
                .Where(v => v.HasValue)
                .Select(v => v!.Value)
                .ToArray();

            if (first == "<AddShift>") means = values;
            else if (first == "<Rescale>") vars = values;
        }

        if (means is null || vars is null || means.Length == 0 || means.Length != vars.Length)
        {
            throw new InvalidDataException(L10n.F("am.mvn 解析失败或均值/方差维度不一致: {0}", path));
        }
        return new CmvnStats { Means = means, Vars = vars };
    }
}

internal static class LfrCmvn
{
    /// <summary>
    /// LFR（Low Frame Rate）拼接：每 <c>n</c> 帧滑动取 <c>m</c> 帧原始特征拼接为一帧。
    /// 对齐 <c>WavFrontend.apply_lfr</c>（本项目固定 m=7, n=6）。
    ///
    /// 左侧用第一帧复制 (m-1)/2 份补齐；尾帧不足 m 帧时用最后一帧重复补齐。
    /// </summary>
    public static float[][] ApplyLfr(float[][] feats, int m, int n)
    {
        if (feats.Length == 0) return Array.Empty<float[]>();

        int leftPad = (m - 1) / 2;
        var padded = new float[leftPad + feats.Length][];
        for (int i = 0; i < leftPad; i++) padded[i] = feats[0];
        Array.Copy(feats, 0, padded, leftPad, feats.Length);

        int originalT = feats.Length;
        int paddedT = originalT + leftPad;
        int dim = feats[0].Length;
        int framesLfr = (int)Math.Ceiling((double)originalT / n);

        var outArr = new float[framesLfr][];
        for (int i = 0; i < framesLfr; i++)
        {
            int start = i * n;
            var row = new float[m * dim];
            if (m <= paddedT - start)
            {
                for (int k = 0; k < m; k++)
                {
                    Array.Copy(padded[start + k], 0, row, k * dim, dim);
                }
            }
            else
            {
                int available = paddedT - start;
                for (int k = 0; k < available; k++)
                {
                    Array.Copy(padded[start + k], 0, row, k * dim, dim);
                }
                var lastFrame = padded[paddedT - 1];
                for (int k = available; k < m; k++)
                {
                    Array.Copy(lastFrame, 0, row, k * dim, dim);
                }
            }
            outArr[i] = row;
        }
        return outArr;
    }

    /// <summary><c>out = (in + mean) * var</c>，逐维度。对齐 <c>WavFrontend.apply_cmvn</c>。</summary>
    public static float[][] ApplyCmvn(float[][] feats, CmvnStats stats)
    {
        var outArr = new float[feats.Length][];
        for (int t = 0; t < feats.Length; t++)
        {
            var row = feats[t];
            var outRow = new float[row.Length];
            for (int d = 0; d < row.Length; d++)
            {
                outRow[d] = (row[d] + stats.Means[d]) * stats.Vars[d];
            }
            outArr[t] = outRow;
        }
        return outArr;
    }

    /// <summary>
    /// <see cref="ApplyLfr"/> 与 <see cref="ApplyCmvn"/> 合并，直接产出行主序展平的 <c>[frames, rowDim]</c> 缓冲区，
    /// 即 ONNX 输入张量的内存布局。逐元素运算与两步实现完全相同（<c>(x + mean) * var</c>），结果逐位一致；
    /// 省掉的是每帧各两次的行数组分配和一次整体拷贝（预览每隔几百毫秒跑一次，长听写时是几 MB 的大对象堆分配）。
    /// </summary>
    public static float[] ApplyLfrCmvnFlat(float[][] feats, int m, int n, CmvnStats stats, out int frames, out int rowDim)
    {
        frames = 0;
        rowDim = 0;
        if (feats.Length == 0) return Array.Empty<float>();

        int leftPad = (m - 1) / 2;
        int originalT = feats.Length;
        int paddedT = originalT + leftPad;
        int dim = feats[0].Length;
        frames = (int)Math.Ceiling((double)originalT / n);
        rowDim = m * dim;

        var flat = new float[frames * rowDim];
        var means = stats.Means;
        var vars = stats.Vars;
        for (int i = 0; i < frames; i++)
        {
            int start = i * n;
            int rowOffset = i * rowDim;
            for (int k = 0; k < m; k++)
            {
                // 左侧用第一帧补齐 leftPad 份；超出尾部时重复最后一帧（与 ApplyLfr 一致）。
                int padded = Math.Min(start + k, paddedT - 1);
                var frame = padded < leftPad ? feats[0] : feats[padded - leftPad];
                int column = k * dim;
                for (int j = 0; j < dim; j++)
                {
                    flat[rowOffset + column + j] = (frame[j] + means[column + j]) * vars[column + j];
                }
            }
        }
        return flat;
    }

    /// <summary>估算 LFR 输出帧数。</summary>
    public static int EstimateLfrFrameCount(int fbankFrames, int n) =>
        fbankFrames <= 0 ? 0 : (fbankFrames + n - 1) / n;

    /// <summary>
    /// 直接消费行主序扁平 fbank 特征并将 LFR + CMVN 结果写入调用方提供的目标缓冲区，
    /// 配合池化缓冲消除每次预览与终稿推理的大对象堆分配，逐位结果与 <see cref="ApplyLfrCmvnFlat(float[][], int, int, CmvnStats, out int, out int)"/> 一致。
    /// </summary>
    public static void ApplyLfrCmvnFlat(
        ReadOnlySpan<float> flatFeats,
        int originalT,
        int dim,
        int m,
        int n,
        CmvnStats stats,
        Span<float> destination,
        out int frames,
        out int rowDim)
    {
        frames = 0;
        rowDim = 0;
        if (originalT <= 0 || dim <= 0) return;

        int leftPad = (m - 1) / 2;
        int paddedT = originalT + leftPad;
        frames = EstimateLfrFrameCount(originalT, n);
        rowDim = m * dim;
        if (destination.Length < frames * rowDim)
        {
            throw new ArgumentException("LFR+CMVN 输出缓冲容量不足", nameof(destination));
        }

        var means = stats.Means;
        var vars = stats.Vars;
        for (int i = 0; i < frames; i++)
        {
            int start = i * n;
            int rowOffset = i * rowDim;
            for (int k = 0; k < m; k++)
            {
                int padded = Math.Min(start + k, paddedT - 1);
                int srcFrame = padded < leftPad ? 0 : padded - leftPad;
                int srcOffset = srcFrame * dim;
                int column = k * dim;
                int dstOffset = rowOffset + column;
                for (int j = 0; j < dim; j++)
                {
                    destination[dstOffset + j] = (flatFeats[srcOffset + j] + means[column + j]) * vars[column + j];
                }
            }
        }
    }
}
