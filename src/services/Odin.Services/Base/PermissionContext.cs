using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json.Serialization;
using Odin.Core;
using Odin.Core.Cryptography.Data;
using Odin.Core.Exceptions;
using Odin.Core.Serialization;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Drives;
using Odin.Services.Peer;
using Serilog;

namespace Odin.Services.Base
{
    [DebuggerDisplay("{Stats}")]
    public class PermissionContext : IGenericCloneable<PermissionContext>
    {
        private readonly bool _isSystem = false;
        private readonly SensitiveByteArray _keyStoreKey;
        public SensitiveByteArray SharedSecretKey { get; private set; }

        /// <summary>
        /// Reads every public drive without its grant there (<see cref="ReadsAsPublic"/>): set by the builders of the
        /// contexts that hold the public-drive grants (ExchangeGrantService with the anonymous drives: connections,
        /// YouAuth domains, apps, home guests; the anonymous V1 and V2 handlers; public transit; link preview) and by the
        /// CDN's.  The owner's needs none (All on every drive), nor the server's (System passes every drive).  Any other
        /// context, a narrowed one such as a peer's direct-read token or the Shamir and feed-writer contexts, is asked
        /// for the drive's Read on a public drive as on any other (#2130).  A new full caller's builder must set it.
        /// </summary>
        public bool ReadsPublicDrives { get; }
        internal Dictionary<string, PermissionGroup> PermissionGroups { get; }

        internal string Stats
        {
            get
            {
                var c1 = this.PermissionGroups.Keys.Count;
                var c2 = this.PermissionGroups.Values.Sum(g => g.DriveGrantCount);
                return $"{c2} drive grants across {c1} permission groups";
            }
        }

        public PermissionContext(
            Dictionary<string, PermissionGroup> permissionGroups,
            SensitiveByteArray sharedSecretKey,
            bool isSystem = false,
            SensitiveByteArray keyStoreKey = null,
            bool readsPublicDrives = false)
        {
            SharedSecretKey = sharedSecretKey;
            PermissionGroups = permissionGroups ?? new Dictionary<string, PermissionGroup>();
            _isSystem = isSystem;
            _keyStoreKey = keyStoreKey;
            ReadsPublicDrives = readsPublicDrives;
        }

        public PermissionContext(PermissionContext other)
        {
            _isSystem = other._isSystem;
            ReadsPublicDrives = other.ReadsPublicDrives;
            _keyStoreKey = other._keyStoreKey?.Clone();
            SharedSecretKey = other.SharedSecretKey?.Clone();
            PermissionGroups = new Dictionary<string, PermissionGroup>();
            foreach (var (key, value) in other.PermissionGroups)
            {
                PermissionGroups[key] = value.Clone();
            }
        }

        public PermissionContext Clone()
        {
            return new PermissionContext(this);
        }

        public void SetSharedSecretKey(SensitiveByteArray value)
        {
            this.SharedSecretKey = value;
        }

        public SensitiveByteArray DecryptUsingKeyStoreKey(SymmetricKeyEncryptedAes encryptedKeyStoreKey)
        {
            return encryptedKeyStoreKey.DecryptKeyClone(GetKeyStoreKey());
        }

        /// <summary>
        /// The hub key of the authenticated principal this context was created for: the caller's
        /// grant key store key (CAT-derived) or, for the owner, the master key. Contexts built
        /// without one (anonymous, system, follower) have none and this throws.
        /// </summary>
        public SensitiveByteArray GetKeyStoreKey()
        {
            if (!(_keyStoreKey?.IsSet() ?? false))
            {
                throw new OdinSecurityException("No key store key found");
            }

            return _keyStoreKey;
        }

        public SensitiveByteArray GetIcrKey(bool failIfNotFound = true)
        {
            foreach (var group in PermissionGroups.Values)
            {
                var key = group.GetIcrKey();
                if (key?.IsSet() ?? false)
                {
                    //TODO: log key as source of permission.
                    return key;
                }
            }

            if (failIfNotFound)
            {
                throw new OdinSecurityException($"No access permitted to the Icr Key");
            }
            
            return null;
        }

        public bool HasDrivePermission(Guid driveId, DrivePermission permission)
        {
            if (_isSystem)
            {
                return true;
            }

            foreach (var key in PermissionGroups.Keys)
            {
                var group = PermissionGroups[key];
                if (group.HasDrivePermission(driveId, permission))
                {
                    //TODO: log key as source of permission.
                    return true;
                }
            }

            return false;
        }

        public void AssertHasAtLeastOneDrivePermission(Guid driveId, params DrivePermission[] permissions)
        {
            if (!permissions.Any(p => HasDrivePermission(driveId, p)))
            {
                throw new OdinSecurityException($"Unauthorized access to drive [{driveId}]");
            }
        }

        public void AssertHasDrivePermission(Guid driveId, DrivePermission permission)
        {
            if (!this.HasDrivePermission(driveId, permission))
            {
                throw new OdinSecurityException($"Unauthorized access to {permission} to drive [{driveId}]");
            }
        }

        public bool HasPermission(int permissionKey)
        {
            if (_isSystem)
            {
                return true;
            }

            foreach (var key in PermissionGroups.Keys)
            {
                var group = PermissionGroups[key];
                if (group.HasPermission(permissionKey))
                {
                    //TODO: log key as source of permission.
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// The one definition of what an ordinary file operation on a peer needs; see <see cref="PeerAccess"/>
        /// </summary>
        public void AssertCanUsePeer(PeerAccess access)
        {
            var key = access == PeerAccess.Write ? PermissionKeys.UseTransitWrite : PermissionKeys.UseTransitRead;
            if (!HasPermission(key))
            {
                throw MissingPermissionKey(access == PeerAccess.Write
                    ? "Sending, updating or deleting files on a peer requires UseTransitWrite"
                    : "Reading or querying a peer's files requires UseTransitRead", key);
            }
        }

        public void AssertHasAtLeastOnePermission(params int[] permissionKeys)
        {
            if (!HasAtLeastOnePermission(permissionKeys))
            {
                throw MissingPermissionKey("Does not have permission", permissionKeys);
            }
        }

        /// <summary>
        /// A refusal a client can tell from any other 403: its code, and the keys any one of which would have done.  They name
        /// only what the call needs, which the caller's own security context and the route already say.
        /// </summary>
        public static OdinSecurityException MissingPermissionKey(string message, params int[] permissionKeys) =>
            new(message, OdinClientErrorCode.MissingPermissionKey)
            {
                Extensions = new Dictionary<string, object> { ["permissionKeys"] = permissionKeys }
            };

        public bool HasAtLeastOnePermission(params int[] permissionKeys)
        {
            return permissionKeys.Any(HasPermission);
        }

        public void AssertHasPermission(int permissionKey)
        {
            if (!HasPermission(permissionKey))
            {
                throw MissingPermissionKey("Does not have permission", permissionKey);
            }
        }

        /// <summary>
        /// Determines if the current request can write to the specified drive
        /// </summary>
        public void AssertCanWriteToDrive(Guid driveId)
        {
            if (!this.HasDrivePermission(driveId, DrivePermission.Write))
            {
                throw new OdinSecurityException($"Unauthorized to write to drive [{driveId}]");
            }
        }

        /// <summary>
        /// Whether the file reads skip the drive's Read for this context: on a public drive, for a context built with
        /// the public-drive grants (<see cref="ReadsPublicDrives"/>).  The file's ACL is asked either way.
        /// </summary>
        private bool ReadsAsPublic(StorageDrive drive) => drive.AllowAnonymousReads && ReadsPublicDrives;

        /// <summary>
        /// The drive-level read rule: Read on the drive, unless the drive is public and this context reads it as public
        /// (<see cref="ReadsAsPublic"/>).
        /// </summary>
        public void AssertCanReadDrive(StorageDrive drive)
        {
            if (!ReadsAsPublic(drive))
            {
                AssertCanReadDrive(drive.Id);
            }
        }

        /// <summary>
        /// <see cref="AssertCanReadDrive(StorageDrive)"/>, with any of <paramref name="orPermissions"/> (Write, Comment) doing
        /// as well as Read
        /// </summary>
        public void AssertCanReadOrWriteDrive(StorageDrive drive, params DrivePermission[] orPermissions)
        {
            if (!ReadsAsPublic(drive))
            {
                AssertHasAtLeastOneDrivePermission(drive.Id, [DrivePermission.Read, .. orPermissions]);
            }
        }

        /// <summary>
        /// Determines if the current request holds Read on the specified drive, public or not: no public-drive skip, which
        /// only the read rule's <see cref="AssertCanReadDrive(StorageDrive)"/> makes
        /// </summary>
        public void AssertCanReadDrive(Guid driveId)
        {
            if (!this.HasDrivePermission(driveId, DrivePermission.Read))
            {
                throw new OdinSecurityException($"Unauthorized to read to drive [{driveId}]");
            }
        }

        /// <summary>
        /// Asserts the caller may read the drive via the temporal-read API: either full <see cref="DrivePermission.Read"/>
        /// or <see cref="DrivePermission.ConditionalTemporalRead"/>. Used only by the dedicated temporal endpoints;
        /// the normal read gates intentionally do NOT accept the temporal flag.
        /// </summary>
        public void AssertCanConditionalTemporalReadDrive(Guid driveId)
        {
            if (!this.HasDrivePermission(driveId, DrivePermission.Read) &&
                !this.HasDrivePermission(driveId, DrivePermission.ConditionalTemporalRead))
            {
                throw new OdinSecurityException($"Unauthorized to temporally read drive [{driveId}]");
            }
        }

        /// <summary>
        /// Returns the resolved circle-level <see cref="DrivePermission.ConditionalTemporalRead"/> window (seconds)
        /// across all permission groups, or null when no group grants temporal read for the drive. The most
        /// permissive (largest) window wins; the drive-level ceiling is applied separately in
        /// <see cref="Odin.Services.Drives.TemporalReadPolicy"/>.
        /// </summary>
        public long? GetTemporalCircleWindowSeconds(Guid driveId)
        {
            long? max = null;
            foreach (var key in PermissionGroups.Keys)
            {
                var w = PermissionGroups[key].GetTemporalReadWindowSeconds(driveId);
                if (w.HasValue && (max == null || w.Value > max.Value))
                {
                    max = w.Value;
                }
            }

            return max;
        }

        public TargetDrive GetTargetDrive(Guid driveId)
        {
            foreach (var key in PermissionGroups.Keys)
            {
                var group = PermissionGroups[key];
                var td = group.GetTargetDrive(driveId);
                if (null != td)
                {
                    //TODO: log key as source of permission.
                    return td;
                }
            }

            throw new OdinSecurityException($"No access permitted to drive {driveId}");
        }

        /// <summary>
        /// Returns the encryption key specific to this app.  This is only available
        /// when the owner is making an HttpRequest.
        /// </summary>
        /// <returns></returns>
        public SensitiveByteArray GetDriveStorageKey(Guid driveId)
        {
            if (TryGetDriveStorageKey(driveId, out var storageKey))
            {
                return storageKey;
            }

            //TODO: this sort of security check feels like it should be in a service..
            throw new OdinSecurityException($"No access permitted to drive {driveId}");
        }

        /// <summary>Whether the caller's grants carry drive <paramref name="driveId"/>'s storage key; the copy opened to tell is wiped.</summary>
        public bool HoldsDriveStorageKey(Guid driveId)
        {
            if (!TryGetDriveStorageKey(driveId, out var storageKey))
            {
                return false;
            }

            storageKey.Wipe();
            return true;
        }

        public bool TryGetDriveStorageKey(Guid driveId, out SensitiveByteArray storageKey)
        {
            storageKey = null;
            foreach (var key in PermissionGroups.Keys)
            {
                var group = PermissionGroups[key];
                storageKey = group.GetDriveStorageKey(driveId, out var grantCount);

                if (grantCount > 1)
                {
                    Log.Warning("Permission group with Key [{key}] has {grantCount} grants for drive [{driveId}]", key, grantCount, driveId);
                }

                var value = storageKey?.GetKey() ?? Array.Empty<byte>();

                if (value.Length > 0)
                {
                    return true;
                }
            }

            return false;
        }

        /// <param name="app">An app caller's zero-knowledge drives and its locked keys to them, shown on their grants,
        /// and its copy of the signing key</param>
        public RedactedPermissionContext Redacted(OdinClientContext app = null)
        {
            return new RedactedPermissionContext()
            {
                PermissionGroups = PermissionGroups.Values.Select(pg => pg.Redacted(app)),
                ZkAppKeyEncryptedSigningPrivateKey = app?.ZkAppKeyEncryptedSigningPrivateKey
            };
        }
    }

    public class RedactedPermissionContext
    {
        public IEnumerable<RedactedPermissionGroup> PermissionGroups { get; init; }

        /// <summary>
        /// For an app that may sign documents (<c>PermissionKeys.SignDocuments</c>) and has been given its copy: the
        /// identity's signing private key (PKCS8), locked with the app's zero-knowledge key, for the app's devices to
        /// open.  Left out for every other caller.
        /// </summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string ZkAppKeyEncryptedSigningPrivateKey { get; init; }
    }
}