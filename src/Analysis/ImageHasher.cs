using System.Security.Cryptography;

namespace MarktplaatsNotifier;

public readonly record struct ImageAnalysis(
    string Hash,
    bool LooksLikeStockPhoto,
    double WhiteBorderRatio,
    double BorderVariance,
    string StockReason);

// Computes a fast perceptual fingerprint + stock-photo border check for JPEG thumbnails with zero external dependencies.
// For Baseline JPEGs (SOF0), decodes the 8x8 luminance DC coefficients into a 9x8 grid (64-bit dHash "d:...")
// AND measures pure-white studio cutout borders (all 4 corners & >=85% outer perimeter pure neutral white with low variance).
// Falls back to a metadata-stripped scan payload hash ("s:...") for progressive or non-JPEG images.
public static class ImageHasher
{
    public static string ComputeHash(byte[] imageBytes) => Analyze(imageBytes).Hash;

    public static ImageAnalysis Analyze(byte[] imageBytes)
    {
        if (imageBytes.Length < 16)
        {
            return new ImageAnalysis("", false, 0, 0, "");
        }

        if (imageBytes[0] == 0xFF && imageBytes[1] == 0xD8)
        {
            if (TryComputeBaselineJpegMetrics(imageBytes, out ulong dhash, out bool looksLikeStock, out double whiteBorderRatio, out double borderVar))
            {
                string reason = looksLikeStock
                    ? $"pure-white studio border ({(int)Math.Round(whiteBorderRatio * 100)}%)"
                    : "";
                return new ImageAnalysis("d:" + dhash.ToString("x16"), looksLikeStock, whiteBorderRatio, borderVar, reason);
            }

            string scanHash = ComputeMetadataStrippedJpegHash(imageBytes);
            if (scanHash != "")
            {
                return new ImageAnalysis("s:" + scanHash, false, 0, 0, "");
            }
        }

        byte[] sha = SHA256.HashData(imageBytes);
        return new ImageAnalysis("s:" + Convert.ToHexString(sha, 0, 8).ToLowerInvariant(), false, 0, 0, "");
    }

    public static bool AreSimilar(string hashA, string hashB, int maxHammingDistance = 6)
    {
        if (string.IsNullOrEmpty(hashA) || string.IsNullOrEmpty(hashB))
        {
            return false;
        }

        if (hashA == hashB)
        {
            return true;
        }

        if (hashA.StartsWith("d:") && hashB.StartsWith("d:") &&
            ulong.TryParse(hashA.AsSpan(2), System.Globalization.NumberStyles.HexNumber, null, out ulong a) &&
            ulong.TryParse(hashB.AsSpan(2), System.Globalization.NumberStyles.HexNumber, null, out ulong b))
        {
            return System.Numerics.BitOperations.PopCount(a ^ b) <= maxHammingDistance;
        }

        return false;
    }

    private static string ComputeMetadataStrippedJpegHash(byte[] data)
    {
        int pos = 2;
        while (pos + 4 < data.Length)
        {
            if (data[pos] != 0xFF)
            {
                pos++;
                continue;
            }

            while (pos < data.Length && data[pos] == 0xFF)
            {
                pos++;
            }
            if (pos >= data.Length)
            {
                break;
            }

            byte marker = data[pos++];
            if (marker == 0xD9)
            {
                break;
            }
            if (marker == 0xDA) // Start of Scan: hash image scan payload
            {
                if (pos + 2 >= data.Length)
                {
                    break;
                }
                int sosLen = (data[pos] << 8) | data[pos + 1];
                int scanStart = pos + sosLen;
                if (scanStart < data.Length)
                {
                    byte[] sha = SHA256.HashData(data.AsSpan(scanStart));
                    return Convert.ToHexString(sha, 0, 8).ToLowerInvariant();
                }
                break;
            }

            if (pos + 2 > data.Length)
            {
                break;
            }
            int segLen = (data[pos] << 8) | data[pos + 1];
            if (segLen < 2)
            {
                break;
            }
            pos += segLen;
        }

        return "";
    }

    // Decodes luminance + chroma DC coefficients of a standard Baseline JPEG (SOF0) into:
    // 1. A 9x8 brightness grid -> 64-bit dHash
    // 2. Outer-border whiteness & chroma neutrality -> studio/catalog stock-photo heuristic
    private static bool TryComputeBaselineJpegMetrics(
        byte[] data,
        out ulong dhash,
        out bool looksLikeStockPhoto,
        out double whiteBorderRatio,
        out double borderVariance)
    {
        dhash = 0;
        looksLikeStockPhoto = false;
        whiteBorderRatio = 0;
        borderVariance = 0;

        int width = 0, height = 0, numComp = 0;
        int[] compId = new int[4];
        int[] hSamp = new int[4];
        int[] vSamp = new int[4];
        int[] quantSel = new int[4];
        int[] dcQuant = new int[] { 16, 17, 17, 17 };
        bool[] hasQuant = new bool[4];
        int[] dcTableSel = new int[4];
        int[] acTableSel = new int[4];
        HuffTable?[] dcTables = new HuffTable?[4];
        HuffTable?[] acTables = new HuffTable?[4];
        int restartInterval = 0;
        int scanStart = -1;
        int scanCompCount = 0;
        int[] scanCompIdx = new int[4];

        int pos = 2;
        while (pos + 2 < data.Length)
        {
            if (data[pos] != 0xFF)
            {
                pos++;
                continue;
            }
            while (pos < data.Length && data[pos] == 0xFF)
            {
                pos++;
            }
            if (pos >= data.Length)
            {
                break;
            }

            byte marker = data[pos++];
            if (marker == 0xD9 || marker == 0x00)
            {
                break;
            }
            if (marker == 0xC2) // Progressive JPEG -> fallback
            {
                return false;
            }
            if (marker >= 0xD0 && marker <= 0xD7)
            {
                continue;
            }

            if (pos + 2 > data.Length)
            {
                return false;
            }
            int len = (data[pos] << 8) | data[pos + 1];
            if (len < 2 || pos + len > data.Length)
            {
                return false;
            }

            int segStart = pos + 2;
            int segEnd = pos + len;

            if (marker == 0xDB) // DQT (Quantization Table) — extract DC quant step q[0]
            {
                int p = segStart;
                while (p < segEnd)
                {
                    byte pqTq = data[p++];
                    int pq = pqTq >> 4;
                    int tq = pqTq & 0x0F;
                    int tableBytes = pq == 0 ? 64 : 128;
                    if (tq > 3 || (pq != 0 && pq != 1) || p + tableBytes > segEnd)
                    {
                        break;
                    }
                    int q0 = pq == 0 ? data[p] : ((data[p] << 8) | data[p + 1]);
                    if (q0 > 0)
                    {
                        dcQuant[tq] = q0;
                        hasQuant[tq] = true;
                    }
                    p += tableBytes;
                }
            }
            else if (marker == 0xC0) // SOF0 Baseline
            {
                if (segStart + 6 > segEnd || data[segStart] != 8)
                {
                    return false;
                }
                height = (data[segStart + 1] << 8) | data[segStart + 2];
                width = (data[segStart + 3] << 8) | data[segStart + 4];
                numComp = data[segStart + 5];
                if (width < 16 || height < 16 || numComp < 1 || numComp > 3)
                {
                    return false;
                }
                int p = segStart + 6;
                for (int i = 0; i < numComp; i++)
                {
                    if (p + 3 > segEnd) return false;
                    compId[i] = data[p];
                    hSamp[i] = data[p + 1] >> 4;
                    vSamp[i] = data[p + 1] & 0x0F;
                    quantSel[i] = data[p + 2] & 0x03;
                    if (hSamp[i] < 1 || hSamp[i] > 2 || vSamp[i] < 1 || vSamp[i] > 2) return false;
                    p += 3;
                }
            }
            else if (marker == 0xDD) // DRI
            {
                if (segStart + 2 <= segEnd)
                {
                    restartInterval = (data[segStart] << 8) | data[segStart + 1];
                }
            }
            else if (marker == 0xC4) // DHT
            {
                int p = segStart;
                while (p < segEnd)
                {
                    byte tcTh = data[p++];
                    int tc = tcTh >> 4;
                    int th = tcTh & 0x0F;
                    if (th > 3 || p + 16 > segEnd) return false;

                    int[] counts = new int[16];
                    int total = 0;
                    for (int i = 0; i < 16; i++)
                    {
                        counts[i] = data[p++];
                        total += counts[i];
                    }
                    if (p + total > segEnd) return false;
                    byte[] syms = new byte[total];
                    Array.Copy(data, p, syms, 0, total);
                    p += total;

                    HuffTable tbl = new HuffTable(counts, syms);
                    if (tc == 0) dcTables[th] = tbl;
                    else acTables[th] = tbl;
                }
            }
            else if (marker == 0xDA) // SOS
            {
                int p = segStart;
                if (width == 0 || numComp == 0 || p >= segEnd) return false;
                scanCompCount = data[p++];
                if (scanCompCount < 1 || scanCompCount > numComp || p + scanCompCount * 2 + 3 > segEnd) return false;
                for (int i = 0; i < scanCompCount; i++)
                {
                    int cid = data[p++];
                    byte tdTa = data[p++];
                    int idx = Array.IndexOf(compId, cid, 0, numComp);
                    int td = tdTa >> 4;
                    int ta = tdTa & 0x0F;
                    if (idx < 0 || td > 3 || ta > 3) return false;
                    scanCompIdx[i] = idx;
                    dcTableSel[idx] = td;
                    acTableSel[idx] = ta;
                }
                scanStart = segEnd;
                break;
            }

            pos = segEnd;
        }

        if (scanStart < 0 || dcTables[dcTableSel[0]] == null || acTables[acTableSel[0]] == null)
        {
            return false;
        }

        int maxH = 1, maxV = 1;
        for (int i = 0; i < numComp; i++)
        {
            if (hSamp[i] > maxH) maxH = hSamp[i];
            if (vSamp[i] > maxV) maxV = vSamp[i];
        }

        int mcuW = maxH * 8;
        int mcuH = maxV * 8;
        int mcusX = (width + mcuW - 1) / mcuW;
        int mcusY = (height + mcuH - 1) / mcuH;
        int blocksX = mcusX * hSamp[0];
        int blocksY = mcusY * vSamp[0];
        if (blocksX < 2 || blocksY < 2 || blocksX * blocksY > 100000)
        {
            return false;
        }

        double[] gridSum = new double[9 * 8];
        int[] gridCount = new int[9 * 8];
        int[] dcPred = new int[4];
        BitReader br = new BitReader(data, scanStart);

        bool canMeasureStock = hasQuant[quantSel[0]] && blocksX >= 6 && blocksY >= 6;
        int qY = dcQuant[quantSel[0]];
        int qCb = numComp >= 3 ? dcQuant[quantSel[1]] : 17;
        int qCr = numComp >= 3 ? dcQuant[quantSel[2]] : 17;
        int borderBlockCount = 0;
        int pureWhiteBorderCount = 0;
        double borderLumSum = 0;
        double borderLumSqSum = 0;
        double minCenterLum = 255.0;
        bool cTL = false, cTR = false, cBL = false, cBR = false;

        int mcuCounter = 0;
        for (int my = 0; my < mcusY; my++)
        {
            for (int mx = 0; mx < mcusX; mx++)
            {
                if (restartInterval > 0 && mcuCounter > 0 && mcuCounter % restartInterval == 0)
                {
                    br.AlignToRestart();
                    Array.Clear(dcPred);
                }
                mcuCounter++;

                bool mcuOnBorder = mx == 0 || mx == mcusX - 1 || my == 0 || my == mcusY - 1;
                int mcuYCount = 0;
                int mcuYWhiteCount = 0;
                bool mcuTL = false, mcuTR = false, mcuBL = false, mcuBR = false;
                bool mcuChromaNeutral = true;

                for (int sc = 0; sc < scanCompCount; sc++)
                {
                    int ci = scanCompIdx[sc];
                    HuffTable? dcT = dcTables[dcTableSel[ci]];
                    HuffTable? acT = acTables[acTableSel[ci]];
                    if (dcT == null || acT == null) return false;

                    int hs = hSamp[ci];
                    int vs = vSamp[ci];
                    for (int bv = 0; bv < vs; bv++)
                    {
                        for (int bh = 0; bh < hs; bh++)
                        {
                            int s = dcT.Decode(ref br);
                            if (s < 0 || s > 11) return false;
                            int diff = s == 0 ? 0 : Extend(br.ReadBits(s), s);
                            dcPred[ci] += diff;

                            // Skip 63 AC coefficients
                            int k = 1;
                            while (k < 64)
                            {
                                int rs = acT.Decode(ref br);
                                if (rs < 0) return false;
                                int r = rs >> 4;
                                int sz = rs & 0x0F;
                                if (sz == 0)
                                {
                                    if (r == 0) break; // EOB
                                    if (r == 15) { k += 16; continue; }
                                    break;
                                }
                                k += r;
                                br.SkipBits(sz);
                                k++;
                            }

                            if (ci == 0) // Luminance channel -> accumulate into 9x8 dHash grid + border stats
                            {
                                int bx = mx * hs + bh;
                                int by = my * vs + bv;
                                int gx = Math.Min(8, bx * 9 / blocksX);
                                int gy = Math.Min(7, by * 8 / blocksY);
                                int gi = gy * 9 + gx;
                                gridSum[gi] += dcPred[0];
                                gridCount[gi]++;

                                if (canMeasureStock)
                                {
                                    double lum = Math.Clamp(128.0 + (dcPred[0] * qY) / 8.0, 0.0, 255.0);
                                    bool isBorder = bx == 0 || bx == blocksX - 1 || by == 0 || by == blocksY - 1;
                                    if (isBorder)
                                    {
                                        borderBlockCount++;
                                        borderLumSum += lum;
                                        borderLumSqSum += lum * lum;
                                        mcuYCount++;
                                        if (lum >= 244.0)
                                        {
                                            mcuYWhiteCount++;
                                            if (bx == 0 && by == 0) mcuTL = true;
                                            if (bx == blocksX - 1 && by == 0) mcuTR = true;
                                            if (bx == 0 && by == blocksY - 1) mcuBL = true;
                                            if (bx == blocksX - 1 && by == blocksY - 1) mcuBR = true;
                                        }
                                    }
                                    else if (lum < minCenterLum)
                                    {
                                        minCenterLum = lum;
                                    }
                                }
                            }
                            else if (canMeasureStock && mcuOnBorder && (ci == 1 || ci == 2))
                            {
                                int qC = ci == 1 ? qCb : qCr;
                                double chromaOffset = Math.Abs((dcPred[ci] * qC) / 8.0);
                                if (chromaOffset > 6.5)
                                {
                                    mcuChromaNeutral = false;
                                }
                            }
                        }
                    }
                }

                if (canMeasureStock && mcuYCount > 0 && mcuChromaNeutral)
                {
                    pureWhiteBorderCount += mcuYWhiteCount;
                    if (mcuTL) cTL = true;
                    if (mcuTR) cTR = true;
                    if (mcuBL) cBL = true;
                    if (mcuBR) cBR = true;
                }
            }
        }

        double[] grid = new double[9 * 8];
        for (int i = 0; i < grid.Length; i++)
        {
            grid[i] = gridCount[i] > 0 ? gridSum[i] / gridCount[i] : 0;
        }

        ulong hash = 0;
        int bit = 0;
        for (int y = 0; y < 8; y++)
        {
            for (int x = 0; x < 8; x++)
            {
                if (grid[y * 9 + x] > grid[y * 9 + x + 1])
                {
                    hash |= 1UL << bit;
                }
                bit++;
            }
        }

        dhash = hash;

        if (canMeasureStock && borderBlockCount >= 20)
        {
            whiteBorderRatio = (double)pureWhiteBorderCount / borderBlockCount;
            double mean = borderLumSum / borderBlockCount;
            borderVariance = Math.Max(0, (borderLumSqSum / borderBlockCount) - mean * mean);
            // Studio cutout stock photo: >=85% pure neutral white border, all 4 corners pure white,
            // uniform border lighting (variance <= 25), and an actual darker subject in the center.
            looksLikeStockPhoto = whiteBorderRatio >= 0.85 &&
                                  cTL && cTR && cBL && cBR &&
                                  borderVariance <= 25.0 &&
                                  minCenterLum < 215.0;
        }

        return true;
    }

    private static int Extend(int v, int t)
    {
        int vt = 1 << (t - 1);
        return v < vt ? v + ((-1 << t) + 1) : v;
    }

    private struct BitReader
    {
        private readonly byte[] data;
        private int pos;
        private int bitBuf;
        private int bitCount;

        public BitReader(byte[] data, int startPos)
        {
            this.data = data;
            pos = startPos;
            bitBuf = 0;
            bitCount = 0;
        }

        public int ReadBit()
        {
            if (bitCount == 0)
            {
                if (pos >= data.Length) return -1;
                byte b = data[pos++];
                if (b == 0xFF)
                {
                    if (pos < data.Length && data[pos] == 0x00)
                    {
                        pos++; // byte stuffing
                    }
                }
                bitBuf = b;
                bitCount = 8;
            }

            bitCount--;
            return (bitBuf >> bitCount) & 1;
        }

        public int ReadBits(int count)
        {
            int val = 0;
            for (int i = 0; i < count; i++)
            {
                int b = ReadBit();
                if (b < 0) return 0;
                val = (val << 1) | b;
            }
            return val;
        }

        public void SkipBits(int count)
        {
            for (int i = 0; i < count; i++)
            {
                if (ReadBit() < 0) break;
            }
        }

        public void AlignToRestart()
        {
            bitCount = 0;
            bitBuf = 0;
            while (pos + 1 < data.Length)
            {
                if (data[pos] == 0xFF && data[pos + 1] >= 0xD0 && data[pos + 1] <= 0xD7)
                {
                    pos += 2;
                    break;
                }
                pos++;
            }
        }
    }

    private sealed class HuffTable
    {
        private readonly int[] maxCode = new int[16];
        private readonly int[] minCode = new int[16];
        private readonly int[] valPtr = new int[16];
        private readonly byte[] syms;

        public HuffTable(int[] counts, byte[] syms)
        {
            this.syms = syms;
            int code = 0;
            int idx = 0;
            for (int i = 0; i < 16; i++)
            {
                if (counts[i] == 0)
                {
                    maxCode[i] = -1;
                }
                else
                {
                    valPtr[i] = idx;
                    minCode[i] = code;
                    code += counts[i];
                    maxCode[i] = code - 1;
                    idx += counts[i];
                }
                code <<= 1;
            }
        }

        public int Decode(ref BitReader br)
        {
            int code = 0;
            for (int i = 0; i < 16; i++)
            {
                int b = br.ReadBit();
                if (b < 0) return -1;
                code = (code << 1) | b;
                if (maxCode[i] >= 0 && code >= minCode[i] && code <= maxCode[i])
                {
                    int sIdx = valPtr[i] + (code - minCode[i]);
                    return (uint)sIdx < (uint)syms.Length ? syms[sIdx] : -1;
                }
            }
            return -1;
        }
    }
}
