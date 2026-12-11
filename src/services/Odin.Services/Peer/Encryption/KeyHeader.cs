using System;
using System.IO;
using Odin.Core;
using Odin.Core.Cryptography.Crypto;
using Odin.Core.Exceptions;

namespace Odin.Services.Peer.Encryption
{
    public class KeyHeader
    {
        public byte[] Iv { get; set; }

        public SensitiveByteArray AesKey { get; set; }

        public SensitiveByteArray Combine()
        {
            return new SensitiveByteArray(ByteArrayUtil.Combine(this.Iv, this.AesKey?.GetKey() ?? []));
        }

        public Stream EncryptDataAesAsStream(string data)
        {
            return this.EncryptDataAesAsStream(data.ToUtf8ByteArray());
        }

        public Stream EncryptDataAesAsStream(byte[] data)
        {
            var cipher = this.EncryptDataAes(data);
            return new MemoryStream(cipher);
        }

        public byte[] EncryptDataAes(byte[] data)
        {
            var key = this.AesKey;
            var cipher = AesCbc.Encrypt(
                data: data,
                key: key,
                iv: this.Iv);

            return cipher;
        }


        public static KeyHeader FromCombinedBytes(byte[] data, int ivLength = 16, int keyLength = 16)
        {
            var (p1, p2) = ByteArrayUtil.Split(data, ivLength, keyLength);
            return new KeyHeader()
            {
                Iv = p1,
                AesKey = new SensitiveByteArray(p2)
            };
        }

        /// <summary>
        /// Creates a new KeyHeader with random 16-byte arrays
        /// </summary>
        /// <returns></returns>
        public static KeyHeader NewRandom16()
        {
            return new KeyHeader()
            {
                Iv = ByteArrayUtil.GetRndByteArray(16),
                AesKey = new SensitiveByteArray(ByteArrayUtil.GetRndByteArray(16))
            };
        }

        public static KeyHeader Empty()
        {
            return new KeyHeader()
            {
                Iv = Guid.Empty.ToByteArray(),
                AesKey = Guid.Empty.ToByteArray().ToSensitiveByteArray()
            };
        }

        /// <summary>An update of an encrypted file must change its key header's IV, as must a new file with another's file key.</summary>
        public static void AssertIvRotated(byte[] newIv, byte[] existingIv)
        {
            if (ByteArrayUtil.EquiByteArrayCompare(newIv, existingIv))
            {
                throw new OdinClientException("When updating a file, or copying its payload to a new one, you must change the Iv",
                    OdinClientErrorCode.MustRotateKeyHeaderIvWhenUpdating);
            }
        }

        public byte[] Decrypt(byte[] encryptedData)
        {
            var aesKey = this.AesKey;
            var bytes = AesCbc.Decrypt(
                cipherText: encryptedData,
                key: aesKey,
                iv: this.Iv);
            return bytes;
        }
    }

    /// <summary>
    /// A key header a client locked with a key the server doesn't hold (<see cref="EncryptedKeyHeader.IsLockedByClient"/>),
    /// carried through a write unopened: a deposit's, sealed to the drive's write-only public key
    /// (<see cref="EncryptionType.Sealed"/>), or a zero-knowledge drive's own, locked with the drive's key by
    /// an owner device (<see cref="EncryptionType.ZkDrive"/>).  Writes store <see cref="Locked"/> as it is.  It
    /// has no AES key; <see cref="KeyHeader.Iv"/> is the IV it shows.  Also a member's update that keeps a shared
    /// file's key (<see cref="EncryptionType.Share"/>, the new IV only), which the owner's server turns into the
    /// file's own key header with that IV (<see cref="Drives.ZkDriveFiles.KeepFileKey"/>).  A comment's on its file's key
    /// (<see cref="EncryptionType.FileKey"/>) is one too.
    /// </summary>
    public sealed class ClientLockedKeyHeader : KeyHeader
    {
        public ClientLockedKeyHeader(EncryptedKeyHeader locked)
        {
            if (!locked.IsOpaqueToServer())
            {
                throw new OdinClientException($"A {locked.Type} key header isn't one a client locked", OdinClientErrorCode.InvalidKeyHeader);
            }

            Locked = locked;
            Iv = locked.Iv;
        }

        public EncryptedKeyHeader Locked { get; }

        public EncryptionType Type => Locked.Type;

        /// <summary>A deposit's key header: sealed to the drive's write-only key (<see cref="EncryptedKeyHeader.IsSealed"/>).</summary>
        public bool IsSealed => Locked.IsSealed();
    }
}
