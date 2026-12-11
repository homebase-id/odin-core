using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using Odin.Core.Exceptions;
using Odin.Core.Time;
using Odin.Services.Drives.DriveCore.Storage;
using Odin.Services.Util;

namespace Odin.Services.Drives.FileSystem.Base.Upload;

/// <summary>
/// Describes the content being uploaded
/// </summary>
public class UploadManifest
{
    public List<UploadManifestPayloadDescriptor> PayloadDescriptors { get; set; } = new();

    public UploadManifestPayloadDescriptor GetPayloadDescriptor(string key)
    {
        return PayloadDescriptors?.SingleOrDefault(p => string.Equals(p.PayloadKey, key, StringComparison.InvariantCultureIgnoreCase));
    }

    public void AssertIsValid()
    {
        //ensure no duplicate payload keys are in the descriptors
        var groupingByPayloadKey = this.PayloadDescriptors?.GroupBy(pd => pd.PayloadKey);
        if (groupingByPayloadKey?.Any(g => g.Count() > 1) ?? false)
        {
            throw new OdinClientException("Duplicate payload keys found in the upload manifest", OdinClientErrorCode.InvalidUpload);
        }

        if (this.PayloadDescriptors?.Any() ?? false)
        {
            foreach (var pd in this.PayloadDescriptors)
            {
                TenantPathManager.AssertValidPayloadKey(pd.PayloadKey);
                pd.CopyFrom?.AssertIsValid();

                var anyMissingThumbnailKey = pd.Thumbnails?.Any(thumb => string.IsNullOrEmpty(thumb.ThumbnailKey?.Trim())) ?? false;
                if (anyMissingThumbnailKey)
                {
                    throw new OdinClientException($"The payload key [{pd.PayloadKey}] as a thumbnail missing a thumbnailKey",
                        OdinClientErrorCode.InvalidUpload);
                }

                // the width and height of all thumbnails must be unique for a given payload key
                var hasDuplicates = pd.Thumbnails?.GroupBy(p => $"{p.PixelWidth}{p.PixelHeight}")
                    .Any(group => group.Count() > 1) ?? false;

                if (hasDuplicates)
                {
                    throw new OdinClientException($"You have duplicate thumbnails for the " +
                                                  $"payloadKey [{pd.PayloadKey}]. in the UploadManifest. " +
                                                  $"You can have multiple thumbnails per payload key, however, " +
                                                  $"the WidthXHeight must be unique.", OdinClientErrorCode.InvalidPayload);
                }
            }
        }
    }

    public bool CopiesPayloads() => PayloadDescriptors?.Any(pd => pd.CopyFrom != null) ?? false;

    /// <summary>
    /// For the writes that don't copy payloads: refused, where <see cref="UploadManifestPayloadDescriptor.CopyFrom"/> would
    /// otherwise be ignored and the file left without the payload.
    /// </summary>
    public void AssertCopiesNoPayloads()
    {
        if (CopiesPayloads())
        {
            throw new OdinClientException("Only a new standard file's payloads can be copied from another file",
                OdinClientErrorCode.InvalidUpload);
        }
    }

    /// <summary>
    /// Sets the UIDs for payloads 
    /// </summary>
    public void ResetPayloadUiDs()
    {
        if (this.PayloadDescriptors != null)
        {
            foreach (var pd in this.PayloadDescriptors)
            {
                //These are created in advance to ensure we can
                //upload thumbnails and payloads in any order
                pd.PayloadUid = UnixTimeUtcUnique.Now();
            }
        }
    }
}

/// <summary>
/// Describes the attributes of the payload of a given PayloadKey
/// </summary>
public class UploadManifestPayloadDescriptor
{
    /// <summary>
    /// Indicates how to treat this payload during an update.
    /// </summary>
    public PayloadUpdateOperationType PayloadUpdateOperationType { get; init; }

    public byte[] Iv { get; set; }
    public string PayloadKey { get; set; }
    public string DescriptorContent { get; set; }

    public string ContentType { get; set; }

    public ThumbnailContent PreviewThumbnail { get; set; }

    /// <summary>
    /// The thumbnails expected for this payload key
    /// </summary>
    public IEnumerable<UploadedManifestThumbnailDescriptor> Thumbnails { get; set; }

    public UnixTimeUtcUnique PayloadUid { get; set; }

    /// <summary>
    /// Optional client-computed hashes, see <see cref="PayloadHash"/>
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PayloadHash Hash { get; set; }

    /// <summary>
    /// Copies the payload and its thumbnails from another of the owner's files, so neither is in the upload. The IV, the
    /// hash and the thumbnails are the source's, whatever this descriptor says; the content type, the descriptor content
    /// and the preview thumbnail are too when this descriptor has none.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PayloadCopySource CopyFrom { get; set; }

    public void AssertIsValid(bool encrypted)
    {
        if (this.PayloadUpdateOperationType == PayloadUpdateOperationType.None)
        {
            throw new OdinClientException($"Missing operation type on payload {this.PayloadKey}", OdinClientErrorCode.InvalidPayload);
        }

        if (this.PayloadUpdateOperationType == PayloadUpdateOperationType.AppendOrOverwrite)
        {
            if(encrypted)
            {
                OdinValidationUtils.AssertNotNull(this.Iv, nameof(Iv));
                OdinValidationUtils.AssertNotEmptyByteArray(this.Iv, nameof(Iv));
            }
            
            TenantPathManager.AssertValidPayloadKey(this.PayloadKey);
            OdinValidationUtils.AssertNotNullOrEmpty(ContentType, nameof(ContentType), $"Payload key {PayloadKey}");

            foreach (var thumb in this.Thumbnails ?? [])
            {
                OdinValidationUtils.AssertNotNullOrEmpty(thumb.ThumbnailKey, nameof(thumb.ThumbnailKey));
            }
        }

        if (this.PayloadUpdateOperationType == PayloadUpdateOperationType.DeletePayload)
        {
            TenantPathManager.AssertValidPayloadKey(this.PayloadKey);
        }
    }
    

    public PackagePayloadDescriptor PackagePayloadDescriptor(Int64 bytesWritten, string fallbackContentType)
    {
        //TODO: remove the fallback in apiv2
        var p = new PackagePayloadDescriptor()
        {
            Iv = this.Iv,
            PayloadKey = this.PayloadKey,
            Uid = this.PayloadUid,
            ContentType = string.IsNullOrEmpty(this.ContentType?.Trim()) ? fallbackContentType : this.ContentType,
            LastModified = UnixTimeUtc.Now(),
            BytesWritten = bytesWritten,
            DescriptorContent = this.DescriptorContent,
            PreviewThumbnail = this.PreviewThumbnail,
            UpdateOperationType = PayloadUpdateOperationType,
            Hash = this.Hash
        };

        return p;
    }
}

public class UploadedManifestThumbnailDescriptor
{
    public string ThumbnailKey { get; set; }

    public int PixelWidth { get; set; }

    public int PixelHeight { get; set; }

    public string ContentType { get; set; }
}