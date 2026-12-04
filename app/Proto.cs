// Minimal protobuf wire-format reader/writer (no external dependencies).
// Only the fields the app needs are decoded; unknown fields are skipped.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace AgentsiiLiveAlerts
{
    sealed class PbField
    {
        public int Number;
        public int Wire;
        public ulong Varint;
        public byte[] Bytes;     // wire type 2
    }

    static class Pb
    {
        public static List<PbField> Parse(byte[] data, int offset, int length)
        {
            var list = new List<PbField>();
            int pos = offset, end = offset + length;
            while (pos < end)
            {
                ulong key = ReadVarint(data, ref pos, end);
                int num = (int)(key >> 3);
                int wire = (int)(key & 7);
                if (num == 0) throw new InvalidDataException("bad protobuf field");
                var f = new PbField { Number = num, Wire = wire };
                switch (wire)
                {
                    case 0: f.Varint = ReadVarint(data, ref pos, end); break;
                    case 1:
                        if (pos + 8 > end) throw new InvalidDataException("truncated");
                        pos += 8; break;
                    case 2:
                        {
                            int len = (int)ReadVarint(data, ref pos, end);
                            if (len < 0 || pos + len > end) throw new InvalidDataException("truncated");
                            f.Bytes = new byte[len];
                            Buffer.BlockCopy(data, pos, f.Bytes, 0, len);
                            pos += len;
                            break;
                        }
                    case 5:
                        if (pos + 4 > end) throw new InvalidDataException("truncated");
                        pos += 4; break;
                    default:
                        throw new InvalidDataException("unsupported wire type " + wire);
                }
                list.Add(f);
            }
            return list;
        }

        public static List<PbField> Parse(byte[] data) { return Parse(data, 0, data.Length); }

        static ulong ReadVarint(byte[] d, ref int pos, int end)
        {
            ulong result = 0; int shift = 0;
            while (true)
            {
                if (pos >= end) throw new InvalidDataException("truncated varint");
                byte b = d[pos++];
                result |= (ulong)(b & 0x7f) << shift;
                if ((b & 0x80) == 0) return result;
                shift += 7;
                if (shift > 63) throw new InvalidDataException("varint too long");
            }
        }

        public static string Str(PbField f) { return f.Bytes == null ? "" : Encoding.UTF8.GetString(f.Bytes); }
        public static long Long(PbField f) { return unchecked((long)f.Varint); }

        // ---- writer ----
        public static void WriteVarint(Stream s, ulong v)
        {
            while (v >= 0x80) { s.WriteByte((byte)(v | 0x80)); v >>= 7; }
            s.WriteByte((byte)v);
        }
        public static void WriteVarintField(Stream s, int field, ulong v)
        {
            WriteVarint(s, (ulong)((field << 3) | 0));
            WriteVarint(s, v);
        }
        public static void WriteBytesField(Stream s, int field, byte[] b)
        {
            WriteVarint(s, (ulong)((field << 3) | 2));
            WriteVarint(s, (ulong)b.Length);
            s.Write(b, 0, b.Length);
        }
        public static void WriteStringField(Stream s, int field, string v)
        {
            WriteBytesField(s, field, Encoding.UTF8.GetBytes(v));
        }
    }
}
