using System.Globalization;
using CBDesktopAgent.Core.Models;
using CBDesktopAgent.Core.OpenAI;
using Microsoft.Data.Sqlite;

namespace CBDesktopAgent.Core.Storage;

/// <summary>
/// Tracks per-model API usage (input, output, reasoning, audio, image, cache read/write)
/// and enforces user-configurable daily & monthly USD budget limits.
/// </summary>
public sealed class CostBudgetTracker : IDisposable
{
    private readonly string _dbPath;
    private readonly string _connectionString;
    private readonly AppSettings _settings;
    private readonly object _lock = new();
    private decimal _inFlightEstimatedUsd;
    private (DateTime DateUtc, long ReadAtTick, decimal Today, decimal Month)? _cachedSpend;
    private readonly HashSet<string> _raisedWarningKeys = new(StringComparer.Ordinal);
    private DateTime _warningDateUtc = DateTime.UtcNow.Date;
    private static readonly AsyncLocal<ReservationTracker?> ActiveReservation = new();

    private sealed class ReservationTracker(decimal reservedUsd, CostBudgetTracker owner) : IDisposable
    {
        private decimal _remaining = Math.Max(0m, reservedUsd);
        private int _disposed;

        public void Consume(decimal recordedUsd)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            lock (owner._lock)
            {
                if (_remaining <= 0m) return;
                decimal deduct = Math.Min(_remaining, Math.Max(0m, recordedUsd));
                _remaining -= deduct;
                owner._inFlightEstimatedUsd = Math.Max(0m, owner._inFlightEstimatedUsd - deduct);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            lock (owner._lock)
            {
                if (_remaining > 0m)
                {
                    owner._inFlightEstimatedUsd = Math.Max(0m, owner._inFlightEstimatedUsd - _remaining);
                    _remaining = 0m;
                }
            }
            if (ReferenceEquals(ActiveReservation.Value, this))
                ActiveReservation.Value = null;
        }
    }

    public event Action<BudgetSnapshot>? BudgetUpdated;
    public event Action<string>? BudgetWarningRaised;

    public CostBudgetTracker(AppSettings settings, string? rootDir = null)
    {
        _settings = settings;
        var dir = rootDir ?? AppSettings.GetAppDataRoot();
        Directory.CreateDirectory(dir);
        _dbPath = Path.Combine(dir, "usage_budget.db");
        _connectionString = new SqliteConnectionStringBuilder { DataSource = _dbPath, DefaultTimeout = 5 }.ToString();
        InitializeDatabase();
    }

    private void InitializeDatabase()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=NORMAL;
            CREATE TABLE IF NOT EXISTS api_usage (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                timestamp_utc TEXT NOT NULL,
                model_id TEXT NOT NULL,
                endpoint TEXT NOT NULL,
                task_id TEXT NOT NULL,
                input_tokens INTEGER NOT NULL,
                cached_input_tokens INTEGER NOT NULL,
                cache_write_tokens INTEGER NOT NULL,
                output_tokens INTEGER NOT NULL,
                reasoning_tokens INTEGER NOT NULL,
                audio_input_tokens INTEGER NOT NULL,
                audio_cached_tokens INTEGER NOT NULL,
                image_input_tokens INTEGER NOT NULL,
                estimated_cost_usd REAL NOT NULL,
                latency_ms INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_usage_ts ON api_usage(timestamp_utc);
            CREATE INDEX IF NOT EXISTS idx_usage_model ON api_usage(model_id);
            CREATE INDEX IF NOT EXISTS idx_usage_task ON api_usage(task_id);
            """;
        cmd.ExecuteNonQuery();

        EnsureColumnExists(conn, "api_usage", "is_estimated_cancelled", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumnExists(conn, "api_usage", "client_request_id", "TEXT");
        using var idxCmd = conn.CreateCommand();
        idxCmd.CommandText = "CREATE INDEX IF NOT EXISTS idx_usage_client_req ON api_usage(client_request_id);";
        idxCmd.ExecuteNonQuery();
    }

    private static void EnsureColumnExists(SqliteConnection conn, string table, string column, string definition)
    {
        using var check = conn.CreateCommand();
        check.CommandText = $"PRAGMA table_info({table});";
        using var r = check.ExecuteReader();
        while (r.Read())
        {
            if (string.Equals(r.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                return;
        }
        using var alter = conn.CreateCommand();
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition};";
        alter.ExecuteNonQuery();
    }

    public bool CanSpend(decimal estimatedNewRequestUsd, out string? reason)
    {
        if (!_settings.PausePaidTasksWhenBudgetExceeded)
        {
            reason = null;
            return true;
        }

        lock (_lock)
        {
            var utcDate = DateTime.UtcNow.Date;
            long nowTick = Environment.TickCount64;
            if (_cachedSpend is not { } spend || spend.DateUtc != utcDate || nowTick - spend.ReadAtTick >= 1000)
            {
                var snap = GetBudgetSnapshot();
                spend = (utcDate, nowTick, snap.TodayCostUsd, snap.MonthCostUsd);
                _cachedSpend = spend;
            }

            decimal projectedMonth = spend.Month + _inFlightEstimatedUsd + estimatedNewRequestUsd;
            decimal projectedDay = spend.Today + _inFlightEstimatedUsd + estimatedNewRequestUsd;

            if (_settings.MonthlyBudgetUsd > 0 && projectedMonth > _settings.MonthlyBudgetUsd)
            {
                reason = $"Monthly budget limit (${_settings.MonthlyBudgetUsd:F2}) reached (current: ${spend.Month:F3}). Update budget in Settings to continue paid API tasks.";
                return false;
            }
            if (_settings.DailyBudgetUsd > 0 && projectedDay > _settings.DailyBudgetUsd)
            {
                reason = $"Daily budget limit (${_settings.DailyBudgetUsd:F2}) reached (today: ${spend.Today:F3}). Update budget in Settings to continue paid API tasks.";
                return false;
            }

            reason = null;
            return true;
        }
    }

    public IDisposable? TryReserve(decimal estimate, out string? reason)
    {
        lock (_lock)
            return CanSpend(estimate, out reason) ? ReserveInFlight(estimate) : null;
    }

    private IDisposable ReserveInFlight(decimal estimatedUsd)
    {
        decimal clamped = Math.Max(0m, estimatedUsd);
        lock (_lock) _inFlightEstimatedUsd += clamped;
        var tracker = new ReservationTracker(clamped, this);
        ActiveReservation.Value = tracker;
        return tracker;
    }

    internal decimal InFlightReservedUsdForTest { get { lock (_lock) return _inFlightEstimatedUsd; } }

    public UsageRecord RecordUsage(UsageRecord record)
    {
        if (record.EstimatedCostUsd <= 0)
            record.EstimatedCostUsd = OpenAiPricingCatalog.EstimateCostUsd(record);

        bool wasReconciledOrDeduplicated = false;
        lock (_lock)
        {
            using var conn = OpenConnection();
            if (!string.IsNullOrWhiteSpace(record.ClientRequestId))
            {
                using var checkCmd = conn.CreateCommand();
                checkCmd.CommandText = "SELECT id, is_estimated_cancelled, estimated_cost_usd FROM api_usage WHERE client_request_id = $reqId LIMIT 1";
                checkCmd.Parameters.AddWithValue("$reqId", record.ClientRequestId);
                using var existing = checkCmd.ExecuteReader();
                if (existing.Read())
                {
                    long existingId = existing.GetInt64(0);
                    bool existingIsEstimated = existing.GetInt32(1) != 0;
                    decimal existingCost = Convert.ToDecimal(existing.GetDouble(2));
                    existing.Close();

                    if (!existingIsEstimated)
                    {
                        // Already recorded confirmed usage for this request — NEVER double-account!
                        record.Id = existingId;
                        record.IsEstimatedCancelled = false;
                        record.EstimatedCostUsd = existingCost;
                        return record;
                    }

                    if (!record.IsEstimatedCancelled)
                    {
                        // Reconcile previously estimated cancelled row in-place with actual confirmed usage!
                        using var upd = conn.CreateCommand();
                        upd.CommandText = """
                            UPDATE api_usage
                            SET endpoint = $ep,
                                input_tokens = $inTok,
                                cached_input_tokens = $cRead,
                                cache_write_tokens = $cWrite,
                                output_tokens = $outTok,
                                reasoning_tokens = $reas,
                                audio_input_tokens = $audIn,
                                audio_cached_tokens = $audCached,
                                image_input_tokens = $imgIn,
                                estimated_cost_usd = $cost,
                                latency_ms = $lat,
                                is_estimated_cancelled = 0
                            WHERE id = $id;
                            """;
                        upd.Parameters.AddWithValue("$ep", record.Endpoint);
                        upd.Parameters.AddWithValue("$inTok", record.InputTokens);
                        upd.Parameters.AddWithValue("$cRead", record.CachedInputTokens);
                        upd.Parameters.AddWithValue("$cWrite", record.CacheWriteTokens);
                        upd.Parameters.AddWithValue("$outTok", record.OutputTokens);
                        upd.Parameters.AddWithValue("$reas", record.ReasoningTokens);
                        upd.Parameters.AddWithValue("$audIn", record.AudioInputTokens);
                        upd.Parameters.AddWithValue("$audCached", record.AudioCachedTokens);
                        upd.Parameters.AddWithValue("$imgIn", record.ImageInputTokens);
                        upd.Parameters.AddWithValue("$cost", (double)record.EstimatedCostUsd);
                        upd.Parameters.AddWithValue("$lat", record.LatencyMs);
                        upd.Parameters.AddWithValue("$id", existingId);
                        upd.ExecuteNonQuery();
                        record.Id = existingId;
                        _cachedSpend = null;
                        wasReconciledOrDeduplicated = true;
                    }
                    else
                    {
                        // Duplicate estimated-cancelled call for the same client request — ignore cleanly!
                        record.Id = existingId;
                        return record;
                    }
                }
            }

            if (!wasReconciledOrDeduplicated)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    INSERT INTO api_usage (
                        timestamp_utc, model_id, endpoint, task_id,
                        input_tokens, cached_input_tokens, cache_write_tokens,
                        output_tokens, reasoning_tokens, audio_input_tokens,
                        audio_cached_tokens, image_input_tokens, estimated_cost_usd, latency_ms,
                        is_estimated_cancelled, client_request_id)
                    VALUES (
                        $ts, $model, $ep, $task,
                        $inTok, $cRead, $cWrite,
                        $outTok, $reas, $audIn,
                        $audCached, $imgIn, $cost, $lat,
                        $estCanc, $reqId);
                    SELECT last_insert_rowid();
                    """;
                cmd.Parameters.AddWithValue("$ts", record.Timestamp.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
                cmd.Parameters.AddWithValue("$model", record.ModelId);
                cmd.Parameters.AddWithValue("$ep", record.Endpoint);
                cmd.Parameters.AddWithValue("$task", record.TaskId);
                cmd.Parameters.AddWithValue("$inTok", record.InputTokens);
                cmd.Parameters.AddWithValue("$cRead", record.CachedInputTokens);
                cmd.Parameters.AddWithValue("$cWrite", record.CacheWriteTokens);
                cmd.Parameters.AddWithValue("$outTok", record.OutputTokens);
                cmd.Parameters.AddWithValue("$reas", record.ReasoningTokens);
                cmd.Parameters.AddWithValue("$audIn", record.AudioInputTokens);
                cmd.Parameters.AddWithValue("$audCached", record.AudioCachedTokens);
                cmd.Parameters.AddWithValue("$imgIn", record.ImageInputTokens);
                cmd.Parameters.AddWithValue("$cost", (double)record.EstimatedCostUsd);
                cmd.Parameters.AddWithValue("$lat", record.LatencyMs);
                cmd.Parameters.AddWithValue("$estCanc", record.IsEstimatedCancelled ? 1 : 0);
                cmd.Parameters.AddWithValue("$reqId", (object?)record.ClientRequestId ?? DBNull.Value);
                record.Id = (long)(cmd.ExecuteScalar() ?? 0L);
                _cachedSpend = null;
            }
        }

        // Prevent double-counting committed spend against the active in-flight reservation!
        ActiveReservation.Value?.Consume(record.EstimatedCostUsd);

        var snap = GetBudgetSnapshot();
        BudgetUpdated?.Invoke(snap);
        bool overDaily = _settings.DailyBudgetUsd > 0 && snap.TodayCostUsd >= _settings.DailyBudgetUsd;
        bool overMonthly = _settings.MonthlyBudgetUsd > 0 && snap.MonthCostUsd >= _settings.MonthlyBudgetUsd;
        bool nearDaily = _settings.DailyBudgetUsd > 0 && snap.TodayCostUsd >= _settings.DailyBudgetUsd * (decimal)_settings.BudgetWarningRatio;

        string? warningBand = null;
        string? warningMessage = null;
        var inv = CultureInfo.InvariantCulture;
        if (snap.IsOverLimit)
        {
            if (overDaily && !overMonthly)
            {
                warningBand = "over_daily";
                warningMessage = string.Format(inv, "Daily API budget limit reached (${0:F3} / ${1:F2}).", snap.TodayCostUsd, _settings.DailyBudgetUsd);
            }
            else
            {
                warningBand = "over_monthly";
                warningMessage = string.Format(inv, "Monthly API budget limit reached (${0:F3} / ${1:F2}).", snap.MonthCostUsd, _settings.MonthlyBudgetUsd);
            }
        }
        else if (snap.IsNearLimit)
        {
            if (nearDaily)
            {
                warningBand = "near_daily";
                warningMessage = string.Format(inv, "Approaching daily API budget limit (${0:F3} / ${1:F2}).", snap.TodayCostUsd, _settings.DailyBudgetUsd);
            }
            else
            {
                warningBand = "near_monthly";
                warningMessage = string.Format(inv, "Approaching monthly API budget limit (${0:F3} / ${1:F2}).", snap.MonthCostUsd, _settings.MonthlyBudgetUsd);
            }
        }

        if (warningBand != null && warningMessage != null)
        {
            bool shouldEmit;
            lock (_lock)
            {
                var today = DateTime.UtcNow.Date;
                if (today != _warningDateUtc)
                {
                    _warningDateUtc = today;
                    _raisedWarningKeys.Clear();
                }
                shouldEmit = _raisedWarningKeys.Add(warningBand);
            }
            if (shouldEmit)
                BudgetWarningRaised?.Invoke(warningMessage);
        }

        return record;
    }

    public BudgetSnapshot GetBudgetSnapshot()
    {
        var nowUtc = DateTimeOffset.UtcNow;
        string dayStart = new DateTimeOffset(nowUtc.Year, nowUtc.Month, nowUtc.Day, 0, 0, 0, TimeSpan.Zero).ToString("O", CultureInfo.InvariantCulture);
        string monthStart = new DateTimeOffset(nowUtc.Year, nowUtc.Month, 1, 0, 0, 0, TimeSpan.Zero).ToString("O", CultureInfo.InvariantCulture);

        decimal todayConfirmed = 0m;
        decimal todayEstimatedCancelled = 0m;
        decimal monthConfirmed = 0m;
        decimal monthEstimatedCancelled = 0m;
        int monthCancelledRequests = 0;
        long totalIn = 0;
        long totalCached = 0;
        var costByModel = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        var reqByModel = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        lock (_lock)
        {
            using var conn = OpenConnection();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT
                        COALESCE(SUM(CASE WHEN is_estimated_cancelled = 0 THEN estimated_cost_usd ELSE 0 END), 0),
                        COALESCE(SUM(CASE WHEN is_estimated_cancelled != 0 THEN estimated_cost_usd ELSE 0 END), 0)
                    FROM api_usage
                    WHERE timestamp_utc >= $day
                    """;
                cmd.Parameters.AddWithValue("$day", dayStart);
                using var r = cmd.ExecuteReader();
                if (r.Read())
                {
                    todayConfirmed = Convert.ToDecimal(r.GetDouble(0));
                    todayEstimatedCancelled = Convert.ToDecimal(r.GetDouble(1));
                }
            }

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT model_id,
                           COUNT(*),
                           COALESCE(SUM(CASE WHEN is_estimated_cancelled = 0 THEN estimated_cost_usd ELSE 0 END), 0),
                           COALESCE(SUM(CASE WHEN is_estimated_cancelled != 0 THEN estimated_cost_usd ELSE 0 END), 0),
                           COALESCE(SUM(CASE WHEN is_estimated_cancelled != 0 THEN 1 ELSE 0 END), 0),
                           COALESCE(SUM(CASE WHEN is_estimated_cancelled = 0 THEN input_tokens ELSE 0 END), 0),
                           COALESCE(SUM(CASE WHEN is_estimated_cancelled = 0 THEN cached_input_tokens ELSE 0 END), 0)
                    FROM api_usage
                    WHERE timestamp_utc >= $month
                    GROUP BY model_id
                    """;
                cmd.Parameters.AddWithValue("$month", monthStart);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var m = reader.GetString(0);
                    var cnt = reader.GetInt64(1);
                    var cConf = Convert.ToDecimal(reader.GetDouble(2));
                    var cCanc = Convert.ToDecimal(reader.GetDouble(3));
                    monthCancelledRequests += (int)reader.GetInt64(4);
                    totalIn += reader.GetInt64(5);
                    totalCached += reader.GetInt64(6);
                    monthConfirmed += cConf;
                    monthEstimatedCancelled += cCanc;
                    costByModel[m] = cConf + cCanc;
                    reqByModel[m] = cnt;
                }
            }
        }

        decimal todayCost = todayConfirmed + todayEstimatedCancelled;
        decimal monthCost = monthConfirmed + monthEstimatedCancelled;
        double cacheRate = totalIn > 0 ? (double)totalCached / totalIn : 0.0;
        bool nearMonthly = _settings.MonthlyBudgetUsd > 0 && monthCost >= _settings.MonthlyBudgetUsd * (decimal)_settings.BudgetWarningRatio;
        bool nearDaily = _settings.DailyBudgetUsd > 0 && todayCost >= _settings.DailyBudgetUsd * (decimal)_settings.BudgetWarningRatio;
        bool overMonthly = _settings.MonthlyBudgetUsd > 0 && monthCost >= _settings.MonthlyBudgetUsd;
        bool overDaily = _settings.DailyBudgetUsd > 0 && todayCost >= _settings.DailyBudgetUsd;

        return new BudgetSnapshot
        {
            TodayCostUsd = todayCost,
            MonthCostUsd = monthCost,
            TodayConfirmedCostUsd = todayConfirmed,
            TodayEstimatedCancelledCostUsd = todayEstimatedCancelled,
            MonthConfirmedCostUsd = monthConfirmed,
            MonthEstimatedCancelledCostUsd = monthEstimatedCancelled,
            MonthCancelledRequests = monthCancelledRequests,
            DailyLimitUsd = _settings.DailyBudgetUsd,
            MonthlyLimitUsd = _settings.MonthlyBudgetUsd,
            IsNearLimit = nearMonthly || nearDaily,
            IsOverLimit = overMonthly || overDaily,
            CacheHitRate = Math.Round(cacheRate, 4),
            CostByModelMonth = costByModel,
            RequestsByModelMonth = reqByModel
        };
    }

    public List<UsageRecord> GetRecentUsage(int limit = 100)
    {
        var list = new List<UsageRecord>();
        lock (_lock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT id, timestamp_utc, model_id, endpoint, task_id,
                       input_tokens, cached_input_tokens, cache_write_tokens,
                       output_tokens, reasoning_tokens, audio_input_tokens,
                       audio_cached_tokens, image_input_tokens, estimated_cost_usd, latency_ms,
                       is_estimated_cancelled, client_request_id
                FROM api_usage
                ORDER BY id DESC LIMIT $lim
                """;
            cmd.Parameters.AddWithValue("$lim", limit);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new UsageRecord
                {
                    Id = r.GetInt64(0),
                    Timestamp = DateTimeOffset.Parse(r.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                    ModelId = r.GetString(2),
                    Endpoint = r.GetString(3),
                    TaskId = r.GetString(4),
                    InputTokens = r.GetInt64(5),
                    CachedInputTokens = r.GetInt64(6),
                    CacheWriteTokens = r.GetInt64(7),
                    OutputTokens = r.GetInt64(8),
                    ReasoningTokens = r.GetInt64(9),
                    AudioInputTokens = r.GetInt64(10),
                    AudioCachedTokens = r.GetInt64(11),
                    ImageInputTokens = r.GetInt64(12),
                    EstimatedCostUsd = Convert.ToDecimal(r.GetDouble(13)),
                    LatencyMs = r.GetInt64(14),
                    IsEstimatedCancelled = !r.IsDBNull(15) && r.GetInt32(15) != 0,
                    ClientRequestId = r.IsDBNull(16) ? null : r.GetString(16)
                });
            }
        }
        return list;
    }

    /// <summary>
    /// Reassigns a previously logged usage row (e.g. a voice STT transcription row logged before task_id existed)
    /// to the spawned task's TaskId so GetTaskUsageSummary reconciles 100% of end-to-end cost (STT + Decisions + Responses).
    /// </summary>
    public bool ReassignTaskId(long usageRecordId, string newTaskId)
    {
        if (usageRecordId <= 0 || string.IsNullOrWhiteSpace(newTaskId)) return false;
        lock (_lock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE api_usage SET task_id = $task WHERE id = $id";
            cmd.Parameters.AddWithValue("$task", newTaskId);
            cmd.Parameters.AddWithValue("$id", usageRecordId);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    /// <summary>
    /// Reconciles an estimated cancelled row in-place once verified billing/usage arrives, preventing any double-accounting.
    /// </summary>
    public bool ReconcileEstimatedUsage(long recordId, UsageRecord actualConfirmed)
    {
        if (recordId <= 0 || actualConfirmed == null) return false;
        if (actualConfirmed.EstimatedCostUsd <= 0)
            actualConfirmed.EstimatedCostUsd = OpenAiPricingCatalog.EstimateCostUsd(actualConfirmed);

        bool updated;
        lock (_lock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE api_usage
                SET endpoint = COALESCE(NULLIF($ep, ''), REPLACE(endpoint, '#cancelled', '')),
                    input_tokens = $inTok,
                    cached_input_tokens = $cRead,
                    cache_write_tokens = $cWrite,
                    output_tokens = $outTok,
                    reasoning_tokens = $reas,
                    audio_input_tokens = $audIn,
                    audio_cached_tokens = $audCached,
                    image_input_tokens = $imgIn,
                    estimated_cost_usd = $cost,
                    latency_ms = CASE WHEN $lat > 0 THEN $lat ELSE latency_ms END,
                    is_estimated_cancelled = 0
                WHERE id = $id;
                """;
            cmd.Parameters.AddWithValue("$ep", actualConfirmed.Endpoint ?? string.Empty);
            cmd.Parameters.AddWithValue("$inTok", actualConfirmed.InputTokens);
            cmd.Parameters.AddWithValue("$cRead", actualConfirmed.CachedInputTokens);
            cmd.Parameters.AddWithValue("$cWrite", actualConfirmed.CacheWriteTokens);
            cmd.Parameters.AddWithValue("$outTok", actualConfirmed.OutputTokens);
            cmd.Parameters.AddWithValue("$reas", actualConfirmed.ReasoningTokens);
            cmd.Parameters.AddWithValue("$audIn", actualConfirmed.AudioInputTokens);
            cmd.Parameters.AddWithValue("$audCached", actualConfirmed.AudioCachedTokens);
            cmd.Parameters.AddWithValue("$imgIn", actualConfirmed.ImageInputTokens);
            cmd.Parameters.AddWithValue("$cost", (double)actualConfirmed.EstimatedCostUsd);
            cmd.Parameters.AddWithValue("$lat", actualConfirmed.LatencyMs);
            cmd.Parameters.AddWithValue("$id", recordId);
            updated = cmd.ExecuteNonQuery() > 0;
            if (updated) _cachedSpend = null;
        }
        if (updated)
            BudgetUpdated?.Invoke(GetBudgetSnapshot());
        return updated;
    }

    /// <summary>
    /// Returns exact, single-source-of-truth usage reconciliation for a specific task_id directly from usage_budget.db,
    /// cleanly separating confirmed server-reported spend from conservative estimated cancelled-request spend (zero double-counting!).
    /// </summary>
    public TaskUsageSummary GetTaskUsageSummary(string taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId))
            return new TaskUsageSummary(0, 0, 0, 0, 0, 0, 0, 0, 0m, 0, 0m, 0);

        lock (_lock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT
                    COALESCE(SUM(CASE WHEN is_estimated_cancelled = 0 THEN 1 ELSE 0 END), 0),
                    COALESCE(SUM(CASE WHEN is_estimated_cancelled = 0 AND lower(endpoint) LIKE '%responses%' THEN 1 ELSE 0 END), 0),
                    COALESCE(SUM(CASE WHEN is_estimated_cancelled = 0 AND lower(endpoint) LIKE '%decisions%' THEN 1 ELSE 0 END), 0),
                    COALESCE(SUM(CASE WHEN is_estimated_cancelled = 0 AND (lower(endpoint) LIKE '%transcri%' OR lower(model_id) LIKE '%transcri%') THEN 1 ELSE 0 END), 0),
                    COALESCE(SUM(CASE WHEN is_estimated_cancelled = 0 THEN input_tokens ELSE 0 END), 0),
                    COALESCE(SUM(CASE WHEN is_estimated_cancelled = 0 THEN cached_input_tokens ELSE 0 END), 0),
                    COALESCE(SUM(CASE WHEN is_estimated_cancelled = 0 THEN output_tokens ELSE 0 END), 0),
                    COALESCE(SUM(CASE WHEN is_estimated_cancelled = 0 THEN reasoning_tokens ELSE 0 END), 0),
                    COALESCE(SUM(CASE WHEN is_estimated_cancelled = 0 THEN estimated_cost_usd ELSE 0 END), 0),
                    COALESCE(SUM(CASE WHEN is_estimated_cancelled = 0 THEN latency_ms ELSE 0 END), 0),
                    COALESCE(SUM(CASE WHEN is_estimated_cancelled != 0 THEN estimated_cost_usd ELSE 0 END), 0),
                    COALESCE(SUM(CASE WHEN is_estimated_cancelled != 0 THEN 1 ELSE 0 END), 0)
                FROM api_usage
                WHERE task_id = $task
                """;
            cmd.Parameters.AddWithValue("$task", taskId);
            using var r = cmd.ExecuteReader();
            if (!r.Read())
                return new TaskUsageSummary(0, 0, 0, 0, 0, 0, 0, 0, 0m, 0, 0m, 0);

            return new TaskUsageSummary(
                TotalCalls: (int)r.GetInt64(0),
                ResponsesCalls: (int)r.GetInt64(1),
                DecisionsCalls: (int)r.GetInt64(2),
                SttCalls: (int)r.GetInt64(3),
                InputTokens: r.GetInt64(4),
                CachedInputTokens: r.GetInt64(5),
                OutputTokens: r.GetInt64(6),
                ReasoningTokens: r.GetInt64(7),
                ConfirmedCostUsd: Math.Round(Convert.ToDecimal(r.GetDouble(8)), 6),
                SumLatencyMs: r.GetInt64(9),
                EstimatedCancelledCostUsd: Math.Round(Convert.ToDecimal(r.GetDouble(10)), 6),
                CancelledCalls: (int)r.GetInt64(11));
        }
    }

    private SqliteConnection OpenConnection()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        return conn;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            try
            {
                using var conn = new SqliteConnection(_connectionString);
                SqliteConnection.ClearPool(conn);
            }
            catch { }
        }
    }
}
