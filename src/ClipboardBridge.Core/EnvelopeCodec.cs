using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace ClipboardBridge.Core
{
    /// <summary>
    /// 剪贴桥信封的编码/解析。线格式固定为单行 ASCII：
    /// @@XCB1|ID=..|P=..|N=..|T=..|NM=..|SM=..|SZ=..|Z=G|D=..
    /// </summary>
    public static class EnvelopeCodec
    {
        public const string Prefix = "@@XCB1|";
        public const int MaxParts = 128;
        public const long MaxPayloadBytes = 128L * 1024 * 1024;
        public const long MaxEnvelopeChars = 256L * 1024 * 1024;

        private const int IdHexLength = 16;
        private const int HashHexLength = 64;

        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        /// <summary>判断文本（忽略首尾空白）是否以信封前缀开头；不做完整校验。</summary>
        public static bool LooksLikeEnvelope(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return false;
            }

            return text.Trim().StartsWith(Prefix, StringComparison.Ordinal);
        }

        /// <summary>
        /// 把传输包编码成一条或多条完整信封。
        /// maxPayloadChars &lt;= 0 时单块；&gt; 0 时每块 D 的字符数不超过该值。
        /// 不修改 package。
        /// </summary>
        public static List<string> EncodeParts(TransferPackage package, int maxPayloadChars)
        {
            return EncodeCore(package, 0, maxPayloadChars);
        }

        /// <summary>
        /// 带分块阈值的编码：整份信封（含头部）不超过 thresholdChars 时单块写入，超过才按每块 ≤ maxPayloadChars 分块。
        /// maxPayloadChars &lt;= 0 或 thresholdChars &lt;= 0 时等同 <see cref="EncodeParts(TransferPackage, int)"/>。不修改 package。
        /// </summary>
        public static List<string> EncodeParts(TransferPackage package, int thresholdChars, int maxPayloadChars)
        {
            return EncodeCore(package, thresholdChars, maxPayloadChars);
        }

        private static List<string> EncodeCore(TransferPackage package, int thresholdChars, int maxPayloadChars)
        {
            if (package == null)
            {
                throw new EnvelopeFormatException("要编码的传输包为空");
            }

            if (package.Payload == null)
            {
                throw new EnvelopeFormatException("要编码的负载为空");
            }

            byte[] payload = package.Payload;
            if (payload.LongLength > MaxPayloadBytes)
            {
                throw new EnvelopeFormatException("负载大小超过上限（128MB）");
            }

            char kindChar = KindToChar(package.Kind);

            string name = package.Name ?? string.Empty;
            string encodedName;
            try
            {
                encodedName = ToBase64Url(StrictUtf8.GetBytes(name));
            }
            catch (EncoderFallbackException ex)
            {
                throw new EnvelopeFormatException("名称包含无效的 Unicode 字符", ex);
            }

            string hash = ComputeSha256Hex(payload);
            byte[] compressed = Gzip(payload);
            string encodedData = ToBase64Url(compressed);
            string id = NewId();

            // 单块信封的头部（前缀 + ID/P=1/N=1/T/NM/SM/SZ/Z=G|D=）：先按单块拼一次量出精确长度，再决定是否需要分块。
            int headerChars = (Prefix + "ID=" + id + "|P=1|N=1|T=" + kindChar + "|NM=" + encodedName + "|SM=" + hash
                + "|SZ=" + payload.LongLength.ToString(CultureInfo.InvariantCulture) + "|Z=G|D=").Length;
            bool thresholdExceeded = false;
            if (maxPayloadChars > 0 && thresholdChars > 0)
            {
                if (headerChars + encodedData.Length <= thresholdChars)
                {
                    maxPayloadChars = 0;
                }
                else
                {
                    // 超过阈值就是要分块：若每块大小足以装下整份载荷（例如阈值 10 MB、每块 3 MB、
                    // 信封 11 MB），按块大小向上取整会得到 1 块，这里改为至少拆成两块。
                    thresholdExceeded = true;
                    if (maxPayloadChars >= encodedData.Length)
                    {
                        maxPayloadChars = Math.Max(1, encodedData.Length / 2);
                    }
                }
            }

            int totalParts;
            if (maxPayloadChars <= 0)
            {
                totalParts = 1;
            }
            else
            {
                long count = ((long)encodedData.Length + maxPayloadChars - 1) / maxPayloadChars;
                if (count > MaxParts)
                {
                    throw new EnvelopeFormatException("分块数量 " + count + " 超过上限 " + MaxParts + "，请增大每块字符数或减小负载");
                }

                totalParts = (int)Math.Max(1L, count);
                if (thresholdExceeded && totalParts < 2)
                {
                    totalParts = 2;
                    int half = Math.Max(1, encodedData.Length / 2);
                    if (half < maxPayloadChars)
                    {
                        maxPayloadChars = half;
                    }
                }
            }

            var parts = new List<string>(totalParts);
            for (int i = 0; i < totalParts; i++)
            {
                string data;
                if (maxPayloadChars <= 0)
                {
                    data = encodedData;
                }
                else
                {
                    int start = i * maxPayloadChars;
                    int length = Math.Min(maxPayloadChars, encodedData.Length - start);
                    data = encodedData.Substring(start, length);
                }

                var builder = new StringBuilder(encodedData.Length / totalParts + 256);
                builder.Append(Prefix)
                    .Append("ID=").Append(id)
                    .Append("|P=").Append((i + 1).ToString(CultureInfo.InvariantCulture))
                    .Append("|N=").Append(totalParts.ToString(CultureInfo.InvariantCulture))
                    .Append("|T=").Append(kindChar)
                    .Append("|NM=").Append(encodedName)
                    .Append("|SM=").Append(hash)
                    .Append("|SZ=").Append(payload.LongLength.ToString(CultureInfo.InvariantCulture))
                    .Append("|Z=G|D=").Append(data);

                string envelope = builder.ToString();
                if (envelope.Length > MaxEnvelopeChars)
                {
                    throw new EnvelopeFormatException("信封长度超过上限（256M 字符）");
                }

                parts.Add(envelope);
            }

            return parts;
        }

        /// <summary>
        /// 严格解析一条信封。容忍首尾空白以及内部空格、\t、\r、\n（这些空白会被移除）。
        /// 失败时返回 false，不抛异常。
        /// </summary>
        public static bool TryParse(string text, out EnvelopePart part, out string error)
        {
            part = null;
            error = null;

            try
            {
                if (text == null)
                {
                    throw new EnvelopeFormatException("信封为空");
                }

                if (text.Length > MaxEnvelopeChars)
                {
                    throw new EnvelopeFormatException("信封长度超过上限（256M 字符）");
                }

                string trimmed = text.Trim();
                if (trimmed.Length == 0)
                {
                    throw new EnvelopeFormatException("信封为空");
                }

                if (!trimmed.StartsWith(Prefix, StringComparison.Ordinal))
                {
                    throw new EnvelopeFormatException("不是剪贴桥信封（前缀不匹配）");
                }

                string clean = StripWhitespace(trimmed);
                if (clean.Length > MaxEnvelopeChars)
                {
                    throw new EnvelopeFormatException("信封长度超过上限（256M 字符）");
                }

                if (!clean.StartsWith(Prefix, StringComparison.Ordinal))
                {
                    throw new EnvelopeFormatException("不是剪贴桥信封（前缀不匹配）");
                }

                part = ParseClean(clean, text);
                error = null;
                return true;
            }
            catch (EnvelopeFormatException ex)
            {
                part = null;
                error = ex.Message;
                return false;
            }
            catch (Exception ex)
            {
                part = null;
                error = "信封解析失败：" + ex.Message;
                return false;
            }
        }

        // ------------------------------------------------------------------
        // 解析实现
        // ------------------------------------------------------------------

        private static EnvelopePart ParseClean(string clean, string raw)
        {
            int pos = Prefix.Length;
            string id = ReadField(clean, ref pos, "ID", false);
            string pText = ReadField(clean, ref pos, "P", false);
            string nText = ReadField(clean, ref pos, "N", false);
            string tText = ReadField(clean, ref pos, "T", false);
            string nmText = ReadField(clean, ref pos, "NM", false);
            string smText = ReadField(clean, ref pos, "SM", false);
            string szText = ReadField(clean, ref pos, "SZ", false);
            string zText = ReadField(clean, ref pos, "Z", false);
            string dText = ReadField(clean, ref pos, "D", true);

            if (!IsLowerHex(id, IdHexLength))
            {
                throw new EnvelopeFormatException("字段 ID 不是 16 位小写十六进制");
            }

            long p = ParseCanonicalNonNegative(pText, "P");
            long n = ParseCanonicalNonNegative(nText, "N");
            if (n < 1 || n > MaxParts)
            {
                throw new EnvelopeFormatException("字段 N 超出范围（1.." + MaxParts + "）");
            }

            if (p < 1 || p > n)
            {
                throw new EnvelopeFormatException("字段 P 超出范围（应在 1..N 之间）");
            }

            TransferKind kind = CharToKind(tText);
            string name = DecodeName(nmText);

            if (!IsLowerHex(smText, HashHexLength))
            {
                throw new EnvelopeFormatException("字段 SM 不是 64 位小写十六进制 SHA-256");
            }

            long size = ParseCanonicalNonNegative(szText, "SZ");
            if (size > MaxPayloadBytes)
            {
                throw new EnvelopeFormatException("字段 SZ 超过最大负载上限（128MB）");
            }

            if (!string.Equals(zText, "G", StringComparison.Ordinal))
            {
                throw new EnvelopeFormatException("字段 Z 只能为 G");
            }

            if (dText.Length == 0)
            {
                throw new EnvelopeFormatException("字段 D 为空");
            }

            if (!IsBase64UrlChars(dText))
            {
                throw new EnvelopeFormatException("字段 D 含非法字符（只允许 base64url：A-Z a-z 0-9 _ -）");
            }

            return new EnvelopePart
            {
                Id = id,
                Index = (int)p,
                Total = (int)n,
                Kind = kind,
                Name = name,
                PayloadHash = smText,
                OriginalSize = size,
                Data = dText,
                Raw = raw
            };
        }

        private static string ReadField(string s, ref int pos, string key, bool last)
        {
            if (pos + key.Length + 1 > s.Length ||
                string.CompareOrdinal(s, pos, key, 0, key.Length) != 0 ||
                s[pos + key.Length] != '=')
            {
                throw new EnvelopeFormatException("信封字段缺失或顺序错误：缺少 " + key + "=");
            }

            int start = pos + key.Length + 1;
            int end = s.IndexOf('|', start);
            if (last)
            {
                if (end >= 0)
                {
                    throw new EnvelopeFormatException("信封末尾有多余字段");
                }

                end = s.Length;
                string value = s.Substring(start, end - start);
                pos = end;
                return value;
            }

            if (end < 0)
            {
                throw new EnvelopeFormatException("信封字段缺失：缺少 " + key + " 之后的分隔符");
            }

            pos = end + 1;
            return s.Substring(start, end - start);
        }

        private static string StripWhitespace(string text)
        {
            int first = -1;
            for (int i = 0; i < text.Length; i++)
            {
                if (IsWhite(text[i]))
                {
                    first = i;
                    break;
                }
            }

            if (first < 0)
            {
                return text;
            }

            var builder = new StringBuilder(text.Length);
            builder.Append(text, 0, first);
            for (int i = first; i < text.Length; i++)
            {
                char c = text[i];
                if (!IsWhite(c))
                {
                    builder.Append(c);
                }
            }

            return builder.ToString();
        }

        private static bool IsWhite(char c)
        {
            return c == ' ' || c == '\t' || c == '\r' || c == '\n';
        }

        private static long ParseCanonicalNonNegative(string text, string field)
        {
            if (string.IsNullOrEmpty(text))
            {
                throw new EnvelopeFormatException("字段 " + field + " 为空");
            }

            if (text.Length > 1 && text[0] == '0')
            {
                throw new EnvelopeFormatException("字段 " + field + " 不是规范的非负整数");
            }

            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c < '0' || c > '9')
                {
                    throw new EnvelopeFormatException("字段 " + field + " 不是有效的非负整数");
                }
            }

            long value;
            if (!long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value))
            {
                throw new EnvelopeFormatException("字段 " + field + " 数值超出范围");
            }

            return value;
        }

        private static string DecodeName(string encoded)
        {
            if (encoded.Length == 0)
            {
                return string.Empty;
            }

            byte[] bytes;
            try
            {
                bytes = DecodeBase64Url(encoded);
            }
            catch (FormatException ex)
            {
                throw new EnvelopeFormatException("字段 NM 不是有效的 base64url", ex);
            }

            try
            {
                return StrictUtf8.GetString(bytes);
            }
            catch (DecoderFallbackException ex)
            {
                throw new EnvelopeFormatException("字段 NM 不是有效的 UTF-8 名称", ex);
            }
        }

        // ------------------------------------------------------------------
        // 内部辅助（供 EnvelopeAssembler 复用）
        // ------------------------------------------------------------------

        internal static bool IsValidId(string text)
        {
            return IsLowerHex(text, IdHexLength);
        }

        internal static bool IsValidHash(string text)
        {
            return IsLowerHex(text, HashHexLength);
        }

        internal static bool IsKnownKind(TransferKind kind)
        {
            return kind == TransferKind.Files || kind == TransferKind.Image || kind == TransferKind.Text;
        }

        internal static bool IsBase64UrlChars(string text)
        {
            if (text == null)
            {
                return false;
            }

            for (int i = 0; i < text.Length; i++)
            {
                if (Base64UrlValue(text[i]) < 0)
                {
                    return false;
                }
            }

            return true;
        }

        internal static string ComputeSha256Hex(byte[] data)
        {
            using (SHA256 sha = SHA256.Create())
            {
                return ToHexLower(sha.ComputeHash(data));
            }
        }

        internal static byte[] DecodeBase64UrlChunks(string[] chunks)
        {
            if (chunks == null)
            {
                throw new FormatException("缺少数据块");
            }

            long totalLength = 0;
            for (int i = 0; i < chunks.Length; i++)
            {
                if (chunks[i] == null)
                {
                    throw new FormatException("数据块为空");
                }

                totalLength += chunks[i].Length;
                if (totalLength > int.MaxValue)
                {
                    throw new FormatException("数据块总长度过大");
                }
            }

            if ((totalLength & 3) == 1)
            {
                throw new FormatException("base64url 总长度无效");
            }

            int length = (int)totalLength;
            int remainder = length & 3;
            byte[] result = new byte[(length / 4) * 3 + (remainder == 2 ? 1 : remainder == 3 ? 2 : 0)];
            int outputPos = 0;
            int accumulator = 0;
            int bits = 0;

            for (int ci = 0; ci < chunks.Length; ci++)
            {
                string chunk = chunks[ci];
                for (int i = 0; i < chunk.Length; i++)
                {
                    int value = Base64UrlValue(chunk[i]);
                    if (value < 0)
                    {
                        throw new FormatException("数据块含非法 base64url 字符");
                    }

                    accumulator = (accumulator << 6) | value;
                    bits += 6;
                    if (bits >= 8)
                    {
                        bits -= 8;
                        result[outputPos++] = (byte)((accumulator >> bits) & 0xFF);
                    }
                }
            }

            if (outputPos != result.Length)
            {
                throw new FormatException("base64url 解码长度异常");
            }

            return result;
        }

        private static byte[] DecodeBase64Url(string text)
        {
            int length = text.Length;
            if ((length & 3) == 1)
            {
                throw new FormatException("base64url 长度无效");
            }

            int padding = (4 - (length & 3)) & 3;
            char[] chars = new char[length + padding];
            for (int i = 0; i < length; i++)
            {
                int value = Base64UrlValue(text[i]);
                if (value < 0)
                {
                    throw new FormatException("base64url 含非法字符");
                }

                chars[i] = value < 26 ? (char)('A' + value)
                    : value < 52 ? (char)('a' + (value - 26))
                    : value < 62 ? (char)('0' + (value - 52))
                    : value == 62 ? '+'
                    : '/';
            }

            for (int i = 0; i < padding; i++)
            {
                chars[length + i] = '=';
            }

            return Convert.FromBase64CharArray(chars, 0, chars.Length);
        }

        private static int Base64UrlValue(char c)
        {
            if (c >= 'A' && c <= 'Z')
            {
                return c - 'A';
            }

            if (c >= 'a' && c <= 'z')
            {
                return c - 'a' + 26;
            }

            if (c >= '0' && c <= '9')
            {
                return c - '0' + 52;
            }

            if (c == '-')
            {
                return 62;
            }

            if (c == '_')
            {
                return 63;
            }

            return -1;
        }

        private static bool IsLowerHex(string text, int expectedLength)
        {
            if (text == null || text.Length != expectedLength)
            {
                return false;
            }

            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f');
                if (!ok)
                {
                    return false;
                }
            }

            return true;
        }

        private static string ToBase64Url(byte[] bytes)
        {
            return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        private static string ToHexLower(byte[] bytes)
        {
            var builder = new StringBuilder(bytes.Length * 2);
            for (int i = 0; i < bytes.Length; i++)
            {
                builder.Append(bytes[i].ToString("x2", CultureInfo.InvariantCulture));
            }

            return builder.ToString();
        }

        private static string NewId()
        {
            byte[] bytes = new byte[8];
            using (RandomNumberGenerator rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(bytes);
            }

            return ToHexLower(bytes);
        }

        private static char KindToChar(TransferKind kind)
        {
            switch (kind)
            {
                case TransferKind.Files:
                    return 'F';
                case TransferKind.Image:
                    return 'I';
                case TransferKind.Text:
                    return 'T';
                default:
                    throw new EnvelopeFormatException("未知的传输类型：" + kind);
            }
        }

        private static TransferKind CharToKind(string text)
        {
            if (text.Length != 1)
            {
                throw new EnvelopeFormatException("字段 T 只能为 F、I 或 T");
            }

            switch (text[0])
            {
                case 'F':
                    return TransferKind.Files;
                case 'I':
                    return TransferKind.Image;
                case 'T':
                    return TransferKind.Text;
                default:
                    throw new EnvelopeFormatException("字段 T 只能为 F、I 或 T");
            }
        }

        private static byte[] Gzip(byte[] payload)
        {
            if (payload.Length == 0)
            {
                // .NET Framework 的 GZipStream 在从未写入数据时不会输出 gzip 头，
                // 空负载直接给出标准的最小 gzip 空流（等价于压缩后的空数据）。
                return new byte[]
                {
                    0x1F, 0x8B, 0x08, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0xFF,
                    0x03, 0x00,
                    0x00, 0x00, 0x00, 0x00,
                    0x00, 0x00, 0x00, 0x00
                };
            }

            using (var output = new MemoryStream())
            {
                using (var gzip = new GZipStream(output, CompressionLevel.Optimal, true))
                {
                    gzip.Write(payload, 0, payload.Length);
                }

                return output.ToArray();
            }
        }
    }
}
