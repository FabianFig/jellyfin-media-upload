using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.MediaUpload.Models;

/// <summary>
/// Durable owner-bound completion receipt persisted inside <c>.receipts</c> so lost responses and retries stay idempotent.
/// </summary>
public sealed class CompletionReceiptRecord
{
    /// <summary>
    /// Gets or sets the batch identifier.
    /// </summary>
    public string BatchId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the owner key (<c>user:&lt;guid&gt;</c>).
    /// </summary>
    public string OwnerKey { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the destination identifier.
    /// </summary>
    public string DestinationId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the destination display name.
    /// </summary>
    public string DestinationName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the target movie folder name.
    /// </summary>
    public string FolderName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the commit nonce bound to publication.
    /// </summary>
    public string CommitNonce { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the published movie directory inode.
    /// </summary>
    public ulong? PublishedDirectoryInode { get; set; }

    /// <summary>
    /// Gets or sets the finalized outcome DTO returned to clients.
    /// </summary>
    public FinaliseSessionResponse Outcome { get; set; } = new();

    /// <summary>
    /// Gets or sets the UTC publication timestamp.
    /// </summary>
    public DateTimeOffset PublishedAtUtc { get; set; }

    /// <summary>
    /// Gets or sets the UTC receipt expiration timestamp.
    /// </summary>
    public DateTimeOffset ExpiresAtUtc { get; set; }
}
