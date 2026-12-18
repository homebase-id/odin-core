using System;
using System.Collections.Generic;
using Odin.Services.Drives.FileSystem.Base.Upload;

namespace Odin.Hosting.UnifiedV2.Drive.Write;

/// <summary>A new file made on the server from payloads of a file already stored, with no bytes uploaded</summary>
public class CopyFileRequestV2
{
    public CopyFileSourceV2 Source { get; set; }

    /// <summary>Null or empty: every payload of the source, each under its own key</summary>
    public List<PayloadCopy> Payloads { get; set; }

    /// <summary>The new file's key header and metadata, as a new file's upload gives them</summary>
    public UploadFileDescriptor File { get; set; }

    /// <summary>
    /// The client token of another of the owner's apps, which reads the source when the caller may not; used for nothing
    /// else.  Null: the caller reads it.
    /// </summary>
    public string SourceToken { get; set; }
}

public class CopyFileSourceV2
{
    public Guid DriveId { get; set; }

    public Guid FileId { get; set; }
}
