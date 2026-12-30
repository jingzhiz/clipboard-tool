using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;

namespace ClipboardBridge.Core
{
    /// <summary>
    /// 按信封 ID 累积分块：支持乱序、重复、缺块与多 ID 交错。
    /// 只有全部校验（gzip、大小、SHA-256）通过后才返回完整 Package。
    /// </summary>
    public sealed class EnvelopeAssembler
    {
        private readonly object _gate = new object();
        private readonly Dictionary<string, Session> _sessions = new Dictionary<string, Session>(StringComparer.Ordinal);

        public EnvelopeAssembler()
        {
        }

        public int SessionCount
        {
            get
            {
                lock (_gate)
                {
                    return _sessions.Count;
                }
            }
        }

        public void Reset()
        {
            lock (_gate)
            {
                _sessions.Clear();
            }
        }

        /// <summary>查询某个未完成会话的进度；会话不存在（未开始或已完成）时返回 false。</summary>
        public bool TryGetProgress(string id, out AssemblyProgress progress)
        {
            progress = null;
            if (id == null)
            {
                return false;
            }

            lock (_gate)
            {
                Session session;
                if (!_sessions.TryGetValue(id, out session))
                {
                    return false;
                }

                progress = Snapshot(id, session);
                return true;
            }
        }

        /// <summary>所有未完成会话的进度快照（接收端据此提示“长时间不齐”的会话）。</summary>
        public IList<AssemblyProgress> GetInProgressSessions()
        {
            lock (_gate)
            {
                var list = new List<AssemblyProgress>(_sessions.Count);
                foreach (KeyValuePair<string, Session> pair in _sessions)
                {
                    list.Add(Snapshot(pair.Key, pair.Value));
                }

                return list;
            }
        }

        private static AssemblyProgress Snapshot(string id, Session session)
        {
            var missing = new List<int>();
            for (int i = 0; i < session.Total; i++)
            {
                if (!session.Filled[i])
                {
                    missing.Add(i + 1);
                }
            }

            return new AssemblyProgress
            {
                Id = id,
                Name = session.Name,
                ReceivedParts = session.Received,
                TotalParts = session.Total,
                MissingParts = missing.ToArray(),
                LastUpdateUtc = session.LastUpdateUtc
            };
        }

        public AssemblyResult AddPart(EnvelopePart part)
        {
            if (part == null)
            {
                throw new EnvelopeFormatException("信封块为空");
            }

            lock (_gate)
            {
                Session existing = null;
                bool hasSession = part.Id != null && _sessions.TryGetValue(part.Id, out existing);
                try
                {
                    ValidatePart(part);
                }
                catch (EnvelopeFormatException)
                {
                    // 携带既有信封 ID 的损坏块同样视为该会话已损坏，丢弃它以免继续拼接不可信数据。
                    if (hasSession)
                    {
                        _sessions.Remove(part.Id);
                    }

                    throw;
                }

                string name = part.Name ?? string.Empty;
                Session session;
                if (hasSession)
                {
                    session = existing;
                    if (session.Total != part.Total ||
                        session.Kind != part.Kind ||
                        !string.Equals(session.Name, name, StringComparison.Ordinal) ||
                        !string.Equals(session.PayloadHash, part.PayloadHash, StringComparison.Ordinal) ||
                        session.OriginalSize != part.OriginalSize)
                    {
                        _sessions.Remove(part.Id);
                        throw new EnvelopeFormatException("块与同一信封 ID 的会话元数据不一致（ID=" + part.Id + "），已丢弃该会话");
                    }

                    int slot = part.Index - 1;
                    if (session.Filled[slot])
                    {
                        if (!string.Equals(session.Chunks[slot], part.Data, StringComparison.Ordinal))
                        {
                            _sessions.Remove(part.Id);
                            throw new EnvelopeFormatException("同一信封 ID 的第 " + part.Index + " 块内容冲突，已丢弃该会话");
                        }

                        return new AssemblyResult
                        {
                            Id = part.Id,
                            Complete = false,
                            DuplicatePart = true,
                            ReceivedParts = session.Received,
                            TotalParts = session.Total,
                            Package = null
                        };
                    }

                    session.Chunks[slot] = part.Data;
                    session.Filled[slot] = true;
                    session.Received++;
                    session.LastUpdateUtc = DateTime.UtcNow;

                    if (session.Received < session.Total)
                    {
                        return new AssemblyResult
                        {
                            Id = part.Id,
                            Complete = false,
                            DuplicatePart = false,
                            ReceivedParts = session.Received,
                            TotalParts = session.Total,
                            Package = null
                        };
                    }

                    _sessions.Remove(part.Id);
                    TransferPackage package = FinalizeSession(session);
                    return new AssemblyResult
                    {
                        Id = part.Id,
                        Complete = true,
                        DuplicatePart = false,
                        ReceivedParts = session.Received,
                        TotalParts = session.Total,
                        Package = package
                    };
                }

                var fresh = new Session
                {
                    Total = part.Total,
                    Kind = part.Kind,
                    Name = name,
                    PayloadHash = part.PayloadHash,
                    OriginalSize = part.OriginalSize,
                    Chunks = new string[part.Total],
                    Filled = new bool[part.Total],
                    Received = 0,
                    LastUpdateUtc = DateTime.UtcNow
                };

                fresh.Chunks[part.Index - 1] = part.Data;
                fresh.Filled[part.Index - 1] = true;
                fresh.Received = 1;

                if (fresh.Received == fresh.Total)
                {
                    TransferPackage package = FinalizeSession(fresh);
                    return new AssemblyResult
                    {
                        Id = part.Id,
                        Complete = true,
                        DuplicatePart = false,
                        ReceivedParts = fresh.Received,
                        TotalParts = fresh.Total,
                        Package = package
                    };
                }

                _sessions[part.Id] = fresh;
                return new AssemblyResult
                {
                    Id = part.Id,
                    Complete = false,
                    DuplicatePart = false,
                    ReceivedParts = 1,
                    TotalParts = part.Total,
                    Package = null
                };
            }
        }

        private static void ValidatePart(EnvelopePart part)
        {
            if (!EnvelopeCodec.IsValidId(part.Id))
            {
                throw new EnvelopeFormatException("信封块的 ID 不是 16 位小写十六进制");
            }

            if (part.Total < 1 || part.Total > EnvelopeCodec.MaxParts)
            {
                throw new EnvelopeFormatException("信封块的总块数超出范围（1.." + EnvelopeCodec.MaxParts + "）");
            }

            if (part.Index < 1 || part.Index > part.Total)
            {
                throw new EnvelopeFormatException("信封块的块索引超出范围（应在 1..N 之间）");
            }

            if (!EnvelopeCodec.IsKnownKind(part.Kind))
            {
                throw new EnvelopeFormatException("信封块的传输类型无效");
            }

            if (part.OriginalSize < 0 || part.OriginalSize > EnvelopeCodec.MaxPayloadBytes)
            {
                throw new EnvelopeFormatException("信封块声明的负载大小超出范围");
            }

            if (!EnvelopeCodec.IsValidHash(part.PayloadHash))
            {
                throw new EnvelopeFormatException("信封块的 SM 不是 64 位小写十六进制 SHA-256");
            }

            if (string.IsNullOrEmpty(part.Data))
            {
                throw new EnvelopeFormatException("信封块的数据为空");
            }

            if (!EnvelopeCodec.IsBase64UrlChars(part.Data))
            {
                throw new EnvelopeFormatException("信封块的数据含非法 base64url 字符");
            }
        }

        private static TransferPackage FinalizeSession(Session session)
        {
            try
            {
                byte[] compressed = EnvelopeCodec.DecodeBase64UrlChunks(session.Chunks);
                byte[] payload = Inflate(compressed, session.OriginalSize);
                string hash = EnvelopeCodec.ComputeSha256Hex(payload);
                if (!string.Equals(hash, session.PayloadHash, StringComparison.Ordinal))
                {
                    throw new EnvelopeFormatException("负载 SHA-256 校验失败，数据已损坏");
                }

                return new TransferPackage
                {
                    Kind = session.Kind,
                    Name = session.Name,
                    Payload = payload
                };
            }
            catch (EnvelopeFormatException)
            {
                throw;
            }
            catch (FormatException ex)
            {
                throw new EnvelopeFormatException("数据块不是有效的 base64url：" + ex.Message, ex);
            }
            catch (InvalidDataException ex)
            {
                throw new EnvelopeFormatException("gzip 数据损坏或格式不正确：" + ex.Message, ex);
            }
            catch (IOException ex)
            {
                throw new EnvelopeFormatException("解压负载失败：" + ex.Message, ex);
            }
            catch (Exception ex)
            {
                throw new EnvelopeFormatException("组装信封失败：" + ex.Message, ex);
            }
        }

        private static byte[] Inflate(byte[] compressed, long declaredSize)
        {
            if (declaredSize < 0 || declaredSize > EnvelopeCodec.MaxPayloadBytes)
            {
                throw new EnvelopeFormatException("声明负载大小超出上限");
            }

            byte[] buffer = new byte[81920];
            using (var input = new MemoryStream(compressed, false))
            using (var gzip = new GZipStream(input, CompressionMode.Decompress))
            using (var output = new MemoryStream((int)Math.Min(declaredSize, 4L * 1024 * 1024)))
            {
                long total = 0;
                while (true)
                {
                    int read = gzip.Read(buffer, 0, buffer.Length);
                    if (read <= 0)
                    {
                        break;
                    }

                    total += read;
                    if (total > declaredSize || total > EnvelopeCodec.MaxPayloadBytes)
                    {
                        throw new EnvelopeFormatException("解压后数据超过声明大小（疑似 zip 炸弹）");
                    }

                    output.Write(buffer, 0, read);
                }

                if (total != declaredSize)
                {
                    throw new EnvelopeFormatException("解压后数据大小与声明不一致");
                }

                return output.ToArray();
            }
        }

        private sealed class Session
        {
            public int Total;
            public TransferKind Kind;
            public string Name;
            public string PayloadHash;
            public long OriginalSize;
            public string[] Chunks;
            public bool[] Filled;
            public int Received;
            public DateTime LastUpdateUtc;
        }
    }
}
