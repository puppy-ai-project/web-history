using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HistoryManager.Core.Interfaces;
using HistoryManager.Core.Models;
using Microsoft.Data.Sqlite;

namespace HistoryManager.Infrastructure.Queue;

public sealed class PendingQueueFullException(long currentBytes, long maxBytes)
    : InvalidOperationException($"Pending upload queue is full ({currentBytes} / {maxBytes} bytes). Collection paused to avoid silent data loss.");

/// <summary>
/// Small local SQLite queue for pending upload batches only (NOT a local history mirror).
/// - Payloads encrypted with AES-256-GCM + random 12-byte nonce
/// - 256-bit key stored in OS credential store (ICredentialStore)
/// - FIFO per (browser, profile_id)
/// - Enforces max capacity (default 100 MB); refuses to enqueue rather than silently dropping
/// - Deletes batches immediately once confirmed committed to Turso
/// </summary>
public sealed class EncryptedSqlitePendingQueue : IPendingQueue
{
    public const string QueueKeySecretName = "pending_queue_aes_key";
    public const long DefaultMaxBytes = 100L * 1024L * 1024L;

    private readonly string _dbPath;
    private readonly ICredentialStore _credentialStore;
    private readonly long _maxBytes;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private byte[]? _cachedKey;
    private bool _schemaInitialized;

    public EncryptedSqlitePendingQueue(ICredentialStore credentialStore)
        : this(GetDefaultQueuePath(), credentialStore, DefaultMaxBytes)
    {
    }

    public EncryptedSqlitePendingQueue(string dbPath, ICredentialStore credentialStore, long maxBytes = DefaultMaxBytes)
    {
        _dbPath = dbPath;
        _credentialStore = credentialStore;
        _maxBytes = maxBytes;
    }

    public static string GetDefaultQueuePath()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return Path.Combine(appData, "HistoryManager", "pending_queue.db");
    }

    public Task EnqueueAsync(PendingBatch batch, CancellationToken ct = default)
        => EnqueueAsync(batch, null, ct);

    public async Task EnqueueAsync(PendingBatch batch, string? targetKey, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(batch);
        await EnsureInitializedAsync(ct);

        var currentSize = await GetCurrentSizeBytesAsync(ct);
        var plainJson = JsonSerializer.SerializeToUtf8Bytes(batch);
        var key = await GetOrCreateKeyAsync(ct);
        var (nonce, tag, ciphertext) = Encrypt(plainJson, key);

        if (currentSize + ciphertext.Length > _maxBytes)
        {
            throw new PendingQueueFullException(currentSize, _maxBytes);
        }

        await using var conn = OpenConnection();
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO pending_batches (batch_id, target_key, browser, profile_id, created_at, nonce, tag, payload)
            VALUES ($batchId, $targetKey, $browser, $profileId, $createdAt, $nonce, $tag, $payload)
            """;
        cmd.Parameters.AddWithValue("$batchId", batch.BatchId);
        cmd.Parameters.AddWithValue("$targetKey", targetKey ?? string.Empty);
        cmd.Parameters.AddWithValue("$browser", batch.Browser);
        cmd.Parameters.AddWithValue("$profileId", batch.ProfileId);
        cmd.Parameters.AddWithValue("$createdAt", batch.CreatedAtUtcUs);
        cmd.Parameters.AddWithValue("$nonce", nonce);
        cmd.Parameters.AddWithValue("$tag", tag);
        cmd.Parameters.AddWithValue("$payload", ciphertext);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public Task<PendingBatch?> PeekNextAsync(string browser, string profileId, CancellationToken ct = default)
        => PeekNextAsync(browser, profileId, null, ct);

    public async Task<PendingBatch?> PeekNextAsync(string browser, string profileId, string? targetKey, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);

        await using var conn = OpenConnection();
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT nonce, tag, payload
            FROM pending_batches
            WHERE target_key = $targetKey AND browser = $browser AND profile_id = $profileId
            ORDER BY seq ASC
            LIMIT 1
            """;
        cmd.Parameters.AddWithValue("$targetKey", targetKey ?? string.Empty);
        cmd.Parameters.AddWithValue("$browser", browser);
        cmd.Parameters.AddWithValue("$profileId", profileId);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return null;

        var nonce = (byte[])reader[0];
        var tag = (byte[])reader[1];
        var ciphertext = (byte[])reader[2];

        var key = await GetOrCreateKeyAsync(ct);
        var plainJson = Decrypt(nonce, tag, ciphertext, key);
        return JsonSerializer.Deserialize<PendingBatch>(plainJson);
    }

    public async Task MarkCommittedAsync(string batchId, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);

        await using var conn = OpenConnection();
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM pending_batches WHERE batch_id = $batchId";
        cmd.Parameters.AddWithValue("$batchId", batchId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public Task<long> GetCurrentSizeBytesAsync(CancellationToken ct = default)
    {
        if (!File.Exists(_dbPath))
            return Task.FromResult(0L);

        var info = new FileInfo(_dbPath);
        return Task.FromResult(info.Length);
    }

    private SqliteConnection OpenConnection()
    {
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString();
        return new SqliteConnection(cs);
    }

    private async Task EnsureInitializedAsync(CancellationToken ct)
    {
        if (_schemaInitialized) return;

        await _initLock.WaitAsync(ct);
        try
        {
            if (_schemaInitialized) return;

            var dir = Path.GetDirectoryName(_dbPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            await using var conn = OpenConnection();
            await conn.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                PRAGMA journal_mode=WAL;
                CREATE TABLE IF NOT EXISTS pending_batches (
                    seq INTEGER PRIMARY KEY AUTOINCREMENT,
                    batch_id TEXT NOT NULL UNIQUE,
                    target_key TEXT NOT NULL DEFAULT '',
                    browser TEXT NOT NULL,
                    profile_id TEXT NOT NULL,
                    created_at INTEGER NOT NULL,
                    nonce BLOB NOT NULL,
                    tag BLOB NOT NULL,
                    payload BLOB NOT NULL
                );
                CREATE INDEX IF NOT EXISTS idx_pending_fifo ON pending_batches(browser, profile_id, seq ASC);
                """;
            await cmd.ExecuteNonQueryAsync(ct);

            // 兼容旧版 pending_queue.db，幂等补充 target_key 列及联合索引
            var hasTargetKey = false;
            await using (var pragmaCmd = conn.CreateCommand())
            {
                pragmaCmd.CommandText = "PRAGMA table_info(pending_batches)";
                await using var reader = await pragmaCmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    if (string.Equals(reader.GetString(1), "target_key", StringComparison.OrdinalIgnoreCase))
                    {
                        hasTargetKey = true;
                        break;
                    }
                }
            }
            if (!hasTargetKey)
            {
                await using var alterCmd = conn.CreateCommand();
                alterCmd.CommandText = "ALTER TABLE pending_batches ADD COLUMN target_key TEXT NOT NULL DEFAULT ''";
                await alterCmd.ExecuteNonQueryAsync(ct);
            }
            await using (var idxCmd = conn.CreateCommand())
            {
                idxCmd.CommandText = "CREATE INDEX IF NOT EXISTS idx_pending_target_fifo ON pending_batches(target_key, browser, profile_id, seq ASC)";
                await idxCmd.ExecuteNonQueryAsync(ct);
            }
            _schemaInitialized = true;
        }
        finally
        {
            _initLock.Release();
        }
    }

    private async Task<byte[]> GetOrCreateKeyAsync(CancellationToken ct)
    {
        if (_cachedKey is not null)
            return _cachedKey;

        var existing = await _credentialStore.GetSecretAsync(QueueKeySecretName, ct);
        if (!string.IsNullOrWhiteSpace(existing))
        {
            var decoded = Convert.FromBase64String(existing);
            if (decoded.Length == 32)
            {
                _cachedKey = decoded;
                return _cachedKey;
            }
        }

        var newKey = RandomNumberGenerator.GetBytes(32);
        await _credentialStore.SaveSecretAsync(QueueKeySecretName, Convert.ToBase64String(newKey), ct);
        _cachedKey = newKey;
        return _cachedKey;
    }

    private static (byte[] Nonce, byte[] Tag, byte[] Ciphertext) Encrypt(byte[] plaintext, byte[] key)
    {
        var nonce = RandomNumberGenerator.GetBytes(AesGcm.NonceByteSizes.MaxSize); // 12 bytes
        var tag = new byte[AesGcm.TagByteSizes.MaxSize]; // 16 bytes
        var ciphertext = new byte[plaintext.Length];

        using var aes = new AesGcm(key, tag.Length);
        aes.Encrypt(nonce, plaintext, ciphertext, tag);
        return (nonce, tag, ciphertext);
    }

    private static byte[] Decrypt(byte[] nonce, byte[] tag, byte[] ciphertext, byte[] key)
    {
        var plaintext = new byte[ciphertext.Length];
        using var aes = new AesGcm(key, tag.Length);
        aes.Decrypt(nonce, ciphertext, tag, plaintext);
        return plaintext;
    }
}
