using System.Collections.Concurrent;
using System.IO;
using BClick.Core.Networking;
using BClick.Core.Protocol;

namespace BClick.App.Services;

public sealed class FileTransferItem
{
    public string TransferId { get; init; } = string.Empty;
    public string FileName { get; init; } = string.Empty;
    public string PeerName { get; init; } = string.Empty;
    public bool IsOutgoing { get; init; }
    public long TotalBytes { get; init; }
    public long TransferredBytes { get; set; }
    public string Status { get; set; } = "In Progress";
    public string? SavedPath { get; set; }

    public double ProgressPercent => TotalBytes <= 0 ? 100 : Math.Min(100, (TransferredBytes * 100.0) / TotalBytes);
    public string DirectionLabel => IsOutgoing ? $"To {PeerName}" : $"From {PeerName}";
    public string SizeText => FormatBytes(TotalBytes);

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024):F1} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
    }
}

/// <summary>
/// Handles chunked, encrypted LAN file transfers for drag-and-drop between PCs.
/// </summary>
public sealed class FileTransferService : IDisposable
{
    private sealed class InboundTransfer : IDisposable
    {
        public required FileTransferItem Item { get; init; }
        public required FileStream Stream { get; init; }
        public required string TempPath { get; init; }
        public required string FinalPath { get; init; }
        public void Dispose() => Stream.Dispose();
    }

    private readonly ConcurrentDictionary<string, InboundTransfer> _inbound = new();
    public string TransfersFolder { get; set; }

    public event Action<FileTransferItem>? TransferUpdated;
    public event Action<string, string>? FileReceived; // (peerName, savedPath)
    public event Action<string>? LogMessage;

    public FileTransferService(string transfersFolder)
    {
        TransfersFolder = transfersFolder;
    }

    public async Task SendFilesAsync(
        EncryptedTcpChannel channel,
        string peerName,
        IEnumerable<string> filePaths,
        CancellationToken ct = default)
    {
        foreach (string path in filePaths)
        {
            if (!File.Exists(path))
                continue;

            var fi = new FileInfo(path);
            string transferId = Guid.NewGuid().ToString("N");
            var item = new FileTransferItem
            {
                TransferId = transferId,
                FileName = fi.Name,
                PeerName = peerName,
                IsOutgoing = true,
                TotalBytes = fi.Length,
                Status = "Sending..."
            };

            TransferUpdated?.Invoke(item);
            LogMessage?.Invoke($"Sending '{fi.Name}' ({FileTransferItem.FormatBytes(fi.Length)}) to {peerName}...");

            try
            {
                await channel.SendAsync(
                    MessageType.FileTransferOffer,
                    PacketCodec.EncodeFileOffer(transferId, fi.Name, fi.Length),
                    ct).ConfigureAwait(false);

                byte[] buffer = new byte[PacketCodec.FileChunkSize];
                long offset = 0;

                await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, PacketCodec.FileChunkSize, useAsync: true);
                int read;
                while ((read = await fs.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await channel.SendAsync(
                        MessageType.FileTransferChunk,
                        PacketCodec.EncodeFileChunk(transferId, offset, buffer, read),
                        ct).ConfigureAwait(false);

                    offset += read;
                    item.TransferredBytes = offset;
                    TransferUpdated?.Invoke(item);
                }

                await channel.SendAsync(
                    MessageType.FileTransferComplete,
                    PacketCodec.EncodeFileTransferId(transferId),
                    ct).ConfigureAwait(false);

                item.Status = "Sent";
                TransferUpdated?.Invoke(item);
                LogMessage?.Invoke($"Sent '{fi.Name}' to {peerName}.");
            }
            catch (Exception ex)
            {
                item.Status = "Failed";
                TransferUpdated?.Invoke(item);
                LogMessage?.Invoke($"Failed sending '{fi.Name}': {ex.Message}");
                try
                {
                    await channel.SendAsync(
                        MessageType.FileTransferCancel,
                        PacketCodec.EncodeFileTransferId(transferId),
                        CancellationToken.None).ConfigureAwait(false);
                }
                catch { }
            }
        }
    }

    public void HandleOffer(string peerName, byte[] payload)
    {
        var (transferId, rawName, fileSize) = PacketCodec.DecodeFileOffer(payload);
        string safeName = SanitizeFileName(rawName);
        Directory.CreateDirectory(TransfersFolder);

        string finalPath = GetUniquePath(Path.Combine(TransfersFolder, safeName));
        string tempPath = finalPath + ".bclickpart";

        var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, PacketCodec.FileChunkSize);
        var item = new FileTransferItem
        {
            TransferId = transferId,
            FileName = Path.GetFileName(finalPath),
            PeerName = peerName,
            IsOutgoing = false,
            TotalBytes = fileSize,
            Status = "Receiving...",
            SavedPath = finalPath
        };

        var inbound = new InboundTransfer
        {
            Item = item,
            Stream = fs,
            TempPath = tempPath,
            FinalPath = finalPath
        };

        _inbound[transferId] = inbound;
        TransferUpdated?.Invoke(item);
        LogMessage?.Invoke($"Receiving '{item.FileName}' ({FileTransferItem.FormatBytes(fileSize)}) from {peerName}...");
    }

    public void HandleChunk(byte[] payload)
    {
        var (transferId, offset, data) = PacketCodec.DecodeFileChunk(payload);
        if (!_inbound.TryGetValue(transferId, out var inbound))
            return;

        lock (inbound)
        {
            if (inbound.Stream.Position != offset)
                inbound.Stream.Seek(offset, SeekOrigin.Begin);
            inbound.Stream.Write(data, 0, data.Length);
            inbound.Item.TransferredBytes += data.Length;
        }
        TransferUpdated?.Invoke(inbound.Item);
    }

    public void HandleComplete(byte[] payload)
    {
        string transferId = PacketCodec.DecodeFileTransferId(payload);
        if (!_inbound.TryRemove(transferId, out var inbound))
            return;

        try
        {
            lock (inbound)
            {
                inbound.Stream.Flush();
                inbound.Dispose();
            }

            if (File.Exists(inbound.TempPath))
                File.Move(inbound.TempPath, inbound.FinalPath, overwrite: true);

            inbound.Item.TransferredBytes = inbound.Item.TotalBytes;
            inbound.Item.Status = "Received";
            TransferUpdated?.Invoke(inbound.Item);
            LogMessage?.Invoke($"Saved '{inbound.Item.FileName}' from {inbound.Item.PeerName} -> {inbound.FinalPath}");
            FileReceived?.Invoke(inbound.Item.PeerName, inbound.FinalPath);
        }
        catch (Exception ex)
        {
            inbound.Item.Status = "Error";
            TransferUpdated?.Invoke(inbound.Item);
            LogMessage?.Invoke($"Error finalizing '{inbound.Item.FileName}': {ex.Message}");
        }
    }

    public void HandleCancel(byte[] payload)
    {
        string transferId = PacketCodec.DecodeFileTransferId(payload);
        if (_inbound.TryRemove(transferId, out var inbound))
        {
            try
            {
                inbound.Dispose();
                if (File.Exists(inbound.TempPath))
                    File.Delete(inbound.TempPath);
            }
            catch { }

            inbound.Item.Status = "Cancelled";
            TransferUpdated?.Invoke(inbound.Item);
        }
    }

    private static string SanitizeFileName(string rawName)
    {
        string name = Path.GetFileName(rawName);
        if (string.IsNullOrWhiteSpace(name)) name = "transferred_file";
        foreach (char c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');
        return name;
    }

    private static string GetUniquePath(string path)
    {
        if (!File.Exists(path)) return path;

        string dir = Path.GetDirectoryName(path) ?? ".";
        string stem = Path.GetFileNameWithoutExtension(path);
        string ext = Path.GetExtension(path);
        for (int i = 1; i < 10000; i++)
        {
            string candidate = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(candidate))
                return candidate;
        }
        return Path.Combine(dir, $"{stem}_{Guid.NewGuid():N}{ext}");
    }

    public void Dispose()
    {
        foreach (var kv in _inbound)
        {
            try
            {
                kv.Value.Dispose();
                if (File.Exists(kv.Value.TempPath))
                    File.Delete(kv.Value.TempPath);
            }
            catch { }
        }
        _inbound.Clear();
    }
}
