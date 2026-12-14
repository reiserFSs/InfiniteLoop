using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace AscNet.Common.Util
{
    public static class Crypto
    {
        public static byte[] XORCrypt(byte[] data, byte[] key)
        {
            if (key.Length == 0)
                throw new ArgumentException("XOR key must not be empty.", nameof(key));
            byte[] encryptedData = GC.AllocateUninitializedArray<byte>(data.Length);
            int keyLen = key.Length;
            for (int i = 0; i < data.Length; i++)
                encryptedData[i] = (byte)(data[i] ^ key[i % keyLen]);

            return encryptedData;
        }

        public static class HaruCrypt
        {
            private static readonly byte[] key = new byte[] { 103, 40, 227, 236, 173, 175, 148, 243, 66, 252, 58, 22, 68, 192, 159, 15, 187, 15, 15, 29, 209, 209, 212, 66, 104, 16, 252, 194, 227, 14, 116, 112, 196, 221, 5, 1, 4, 173, 165, 69, 45, 193, 95, 10, 67, 38, 167, 239, 96, 184, 133, 75, 152, 196, 36, 121, 251, 7, 73, 82, 219, 25, 118, 70, 153, 232, 120, 120, 147, 10, 88, 106, 214, 187, 216, 49, 224, 57, 1, 233, 110, 40, 65, 85, 246, 197, 4, 20, 56, 74, 245, 41, 63, 169, 188, 104, 89, 49, 115, 254, 100, 77, 79, 11, 148, 242, 95, 88, 241, 111, 48, 130, 169, 200, 224, 135, 121, 161, 72, 84, 5, 100, 135, 70, 141, 94, 244, 114, 58, 28, 87, 181, 205, 221, 154, 184, 197, 98, 210, 202, 252, 124, 144, 9, 112, 163, 24, 254, 119, 188, 5, 230, 40, 79, 171, 17, 156, 212, 134, 41, 79, 134, 26, 251, 123, 219, 191, 136, 21, 84, 192, 91, 24, 33, 68, 101, 85, 61, 186, 215, 191, 37, 45, 51, 117, 227, 14, 145, 56, 43, 32, 67, 48, 98, 192, 41, 136, 223, 50, 163, 97, 251, 174, 59, 59, 147, 237, 177, 31, 159, 52, 243, 245, 247, 148, 139, 21, 92, 139, 80, 47, 4, 105, 59, 227, 220, 180, 231, 176, 187, 205, 203, 148, 121, 98, 90, 87, 131, 245, 3, 63, 239, 57, 117, 102, 134, 40, 172, 60, 128, 108, 102, 216, 247, 133, 102 };

            public static void Encrypt(byte[] content) => Encrypt(content.AsSpan());

            public static void Encrypt(byte[] content, int offset, int count) => Encrypt(content.AsSpan(offset, count));

            public static void Encrypt(Span<byte> data)
            {
                int count = data.Length;
                if (count == 0)
                    return;

                ref byte buf = ref MemoryMarshal.GetReference(data);
                ref byte k = ref MemoryMarshal.GetArrayDataReference(key);
                uint keyLenByte = Unsafe.Add(ref k, count & 255);
                int last = count - 1;

                // i == 0 (no previous cipher byte)
                uint cur = buf;
                uint next = last > 0 ? Unsafe.Add(ref buf, 1) : 0u;
                uint v = cur ^ keyLenByte ^ k;
                int shift = (int)((next + (uint)count) & 7u);
                v = ((v << (8 - shift)) | (v >> shift)) & 0xFFu;
                buf = (byte)v;
                uint prev = v;

                for (int i = 1; i < last; i++)
                {
                    cur = next;
                    next = Unsafe.Add(ref buf, i + 1);
                    v = cur ^ keyLenByte ^ prev ^ Unsafe.Add(ref k, i & 255);
                    shift = (int)((next + (uint)count) & 7u);
                    v = ((v << (8 - shift)) | (v >> shift)) & 0xFFu;
                    Unsafe.Add(ref buf, i) = (byte)v;
                    prev = v;
                }

                if (last > 0)
                {
                    v = next ^ keyLenByte ^ prev ^ Unsafe.Add(ref k, last & 255);
                    shift = count & 7;
                    v = ((v << (8 - shift)) | (v >> shift)) & 0xFFu;
                    Unsafe.Add(ref buf, last) = (byte)v;
                }
            }

            public static void Decrypt(byte[] content) => Decrypt(content.AsSpan());

            public static void Decrypt(Span<byte> data)
            {
                int count = data.Length;
                if (count == 0)
                    return;

                ref byte buf = ref MemoryMarshal.GetReference(data);
                ref byte k = ref MemoryMarshal.GetArrayDataReference(key);
                uint keyLenByte = Unsafe.Add(ref k, count & 255);

                uint nextPlain = 0u;
                for (int i = count - 1; i > 0; i--)
                {
                    uint v = Unsafe.Add(ref buf, i);
                    int shift = (int)((nextPlain + (uint)count) & 7u);
                    v = ((v >> (8 - shift)) | (v << shift)) & 0xFFu;
                    v ^= (uint)(Unsafe.Add(ref k, i & 255) ^ Unsafe.Add(ref buf, i - 1)) ^ keyLenByte;
                    Unsafe.Add(ref buf, i) = (byte)v;
                    nextPlain = v;
                }

                // i == 0
                {
                    uint v = buf;
                    int shift = (int)((nextPlain + (uint)count) & 7u);
                    v = ((v >> (8 - shift)) | (v << shift)) & 0xFFu;
                    v ^= (uint)k ^ keyLenByte;
                    buf = (byte)v;
                }
            }
        }
    }
}
