using System.Globalization;
using System.Text;
using Keyana.Core;
using Microsoft.Data.Sqlite;

namespace Keyana.Storage;

public sealed class KeyanaRepository : IDisposable, IMinuteBucketStore, IAppMinuteBucketStore
{
    public const int CurrentSchemaVersion = 4;

    /// <summary>
    /// 版本 n-1 → n 的增量 DDL 清单。新增版本时在这里追加一条
    /// <c>(目标版本, 增量 DDL)</c>。
    ///
    /// 不要修改已有条目：它们的职责是把老库升到当年的版本，改动会让已经升过级的
    /// 数据库对不上。
    ///
    /// v2：滚轮距离从「按格折算的次数」里拆出来，单独两列存原始 delta。
    /// 历史行的两列为 0、旧的格数仍留在 counts 里，不回填、不改写——
    /// 旧数据的口径是历史事实，没有可靠办法还原成真实 delta。
    ///
    /// v3：新增应用维度的分钟表。全局 minute_buckets 一行不动，应用表只做旁路记录：
    /// 历史数据没有应用标签，无法回填，应用页从升级之后才开始有数据。
    ///
    /// v4：新增 app_tags 标签表，承载用户主动勾选的「打字场景」应用集合。只是本地布尔
    /// 元数据，不新增任何采集，也不改任何统计口径；默认空表，全部由用户勾选写入。
    /// </summary>
    private static readonly (int TargetVersion, string Sql)[] SchemaMigrations =
    [
        (2, """
            ALTER TABLE minute_buckets ADD COLUMN wheel_distance_up INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE minute_buckets ADD COLUMN wheel_distance_down INTEGER NOT NULL DEFAULT 0;
            """),
        (3, """
            CREATE TABLE IF NOT EXISTS app_minute_buckets (
                bucket_start_utc INTEGER NOT NULL CHECK(bucket_start_utc % 60 = 0),
                app_name TEXT NOT NULL,
                keymap_version INTEGER NOT NULL,
                counts BLOB NOT NULL,
                total_count INTEGER NOT NULL CHECK(total_count >= 0),
                foreground_ms INTEGER NOT NULL CHECK(foreground_ms >= 0),
                wheel_distance_up INTEGER NOT NULL DEFAULT 0,
                wheel_distance_down INTEGER NOT NULL DEFAULT 0,
                updated_at_utc INTEGER NOT NULL,
                PRIMARY KEY (bucket_start_utc, app_name)
            ) WITHOUT ROWID;

            CREATE INDEX IF NOT EXISTS idx_app_minute_buckets_app
                ON app_minute_buckets(app_name, bucket_start_utc);
            """),
        (4, """
            CREATE TABLE IF NOT EXISTS app_tags (
                app_name TEXT NOT NULL,
                tag TEXT NOT NULL,
                PRIMARY KEY (app_name, tag)
            ) WITHOUT ROWID;
            """),
    ];

    private readonly string _connectionString;

    public KeyanaRepository(string databasePath)
    {
        DatabasePath = Path.GetFullPath(databasePath);
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = true,
        };
        _connectionString = builder.ToString();
    }

    public string DatabasePath { get; }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        var directory = Path.GetDirectoryName(DatabasePath)
            ?? throw new InvalidOperationException("数据库路径缺少父目录。");
        Directory.CreateDirectory(directory);

        await using var connection = await OpenConnectionAsync(cancellationToken);
        await ExecuteNonQueryAsync(connection, null, "PRAGMA journal_mode=WAL;", cancellationToken);
        await ExecuteNonQueryAsync(connection, null, "PRAGMA synchronous=NORMAL;", cancellationToken);
        await ExecuteNonQueryAsync(connection, null, "PRAGMA wal_autocheckpoint=256;", cancellationToken);

        var integrity = await ExecuteScalarStringAsync(connection, "PRAGMA quick_check;", cancellationToken);
        if (!string.Equals(integrity, "ok", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"SQLite 快速完整性检查失败：{integrity}");
        }

        var schemaVersion = checked((int)await ExecuteScalarLongAsync(
            connection,
            "PRAGMA user_version;",
            cancellationToken));
        if (schemaVersion > CurrentSchemaVersion)
        {
            throw new InvalidDataException(
                $"数据库版本 {schemaVersion} 高于当前程序支持的 {CurrentSchemaVersion}，已拒绝修改。");
        }

        await ApplySchemaMigrationsAsync(connection, schemaVersion, cancellationToken);
    }

    /// <summary>
    /// 把数据库逐版本推进到 <see cref="CurrentSchemaVersion"/>。
    ///
    /// 每一步单独开事务，并同时推进 <c>PRAGMA user_version</c> 与
    /// <c>app_meta.schema_version</c>，两者必须保持一致——前者是程序判断版本的依据，
    /// 后者是可读的元数据，历史上曾经各写各的。
    ///
    /// 迁移结束后校验版本确实到位：如果只把 <see cref="CurrentSchemaVersion"/> 调大
    /// 却忘了往 <see cref="SchemaMigrations"/> 里加条目，这里会立刻抛异常，
    /// 而不是让程序对着半新半旧的库继续读写。
    /// </summary>
    private static async Task ApplySchemaMigrationsAsync(
        SqliteConnection connection,
        int currentVersion,
        CancellationToken cancellationToken)
    {
        if (currentVersion == 0)
        {
            await CreateSchemaAsync(connection, cancellationToken);
            currentVersion = 1;
        }

        foreach (var (targetVersion, sql) in SchemaMigrations)
        {
            if (currentVersion >= targetVersion)
            {
                continue;
            }

            await using var transaction =
                (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
            await ExecuteNonQueryAsync(connection, transaction, sql, cancellationToken);
            await ExecuteNonQueryAsync(
                connection,
                transaction,
                $"PRAGMA user_version={targetVersion};",
                cancellationToken);
            await ExecuteNonQueryAsync(
                connection,
                transaction,
                $"""
                INSERT INTO app_meta(name, value) VALUES('schema_version', '{targetVersion}')
                ON CONFLICT(name) DO UPDATE SET value = excluded.value;
                """,
                cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            currentVersion = targetVersion;
        }

        if (currentVersion != CurrentSchemaVersion)
        {
            throw new InvalidDataException(
                $"数据库迁移不完整：已到版本 {currentVersion}，期望 {CurrentSchemaVersion}。" +
                "请检查 KeyanaRepository.SchemaMigrations 是否缺少对应的迁移条目。");
        }
    }

    public async Task<MinuteBucketSnapshot?> GetMinuteBucketAsync(
        long bucketStartUtc,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT keymap_version, counts, wheel_distance_up, wheel_distance_down
            FROM minute_buckets
            WHERE bucket_start_utc = $start;
            """;
        command.Parameters.AddWithValue("$start", bucketStartUtc);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        ValidateKeyMapVersion(reader.GetInt32(0));
        return new MinuteBucketSnapshot(
            bucketStartUtc,
            CountVectorCodec.Decode((byte[])reader[1]),
            reader.GetInt64(2),
            reader.GetInt64(3));
    }

    public async Task UpsertMinuteBucketAsync(
        MinuteBucketSnapshot snapshot,
        CancellationToken cancellationToken = default)
    {
        ValidateMinuteSnapshot(snapshot);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO minute_buckets (
                    bucket_start_utc, keymap_version, counts, total_count,
                    wheel_distance_up, wheel_distance_down, updated_at_utc)
                VALUES ($start, $keymap, $counts, $total, $distanceUp, $distanceDown, $updated)
                ON CONFLICT(bucket_start_utc) DO UPDATE SET
                    keymap_version = excluded.keymap_version,
                    counts = excluded.counts,
                    total_count = excluded.total_count,
                    wheel_distance_up = excluded.wheel_distance_up,
                    wheel_distance_down = excluded.wheel_distance_down,
                    updated_at_utc = excluded.updated_at_utc;
                """;
            command.Parameters.AddWithValue("$start", snapshot.BucketStartUtc);
            command.Parameters.AddWithValue("$keymap", CountVectorCodec.KeyMapVersion);
            command.Parameters.AddWithValue("$counts", CountVectorCodec.Encode(snapshot.Counts));
            command.Parameters.AddWithValue("$total", snapshot.TotalCount);
            command.Parameters.AddWithValue("$distanceUp", snapshot.WheelDistanceUp);
            command.Parameters.AddWithValue("$distanceDown", snapshot.WheelDistanceDown);
            command.Parameters.AddWithValue("$updated", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await RebuildTenMinuteRollupAsync(connection, transaction, snapshot.BucketStartUtc, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AppMinuteBucketSnapshot>> GetAppMinuteBucketsAsync(
        long bucketStartUtc,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT app_name, keymap_version, counts, foreground_ms,
                   wheel_distance_up, wheel_distance_down
            FROM app_minute_buckets
            WHERE bucket_start_utc = $start;
            """;
        command.Parameters.AddWithValue("$start", bucketStartUtc);

        var rows = new List<AppMinuteBucketSnapshot>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            ValidateKeyMapVersion(reader.GetInt32(1));
            rows.Add(new AppMinuteBucketSnapshot(
                bucketStartUtc,
                reader.GetString(0),
                CountVectorCodec.Decode((byte[])reader[2]),
                reader.GetInt64(3),
                reader.GetInt64(4),
                reader.GetInt64(5)));
        }

        return rows;
    }

    /// <summary>
    /// 整批覆盖写入同一分钟的应用行。行数等于该分钟内出现过的应用数（通常个位数），
    /// 所以一次事务 + 复用同一条命令即可，不需要分批。
    /// </summary>
    public async Task UpsertAppMinuteBucketsAsync(
        IReadOnlyList<AppMinuteBucketSnapshot> rows,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (rows.Count == 0)
        {
            return;
        }

        foreach (var row in rows)
        {
            ValidateAppSnapshot(row);
        }

        var updatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction =
            (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO app_minute_buckets (
                bucket_start_utc, app_name, keymap_version, counts, total_count,
                foreground_ms, wheel_distance_up, wheel_distance_down, updated_at_utc)
            VALUES ($start, $app, $keymap, $counts, $total, $foreground, $distanceUp, $distanceDown, $updated)
            ON CONFLICT(bucket_start_utc, app_name) DO UPDATE SET
                keymap_version = excluded.keymap_version,
                counts = excluded.counts,
                total_count = excluded.total_count,
                foreground_ms = excluded.foreground_ms,
                wheel_distance_up = excluded.wheel_distance_up,
                wheel_distance_down = excluded.wheel_distance_down,
                updated_at_utc = excluded.updated_at_utc;
            """;

        var startParameter = command.Parameters.Add("$start", SqliteType.Integer);
        var appParameter = command.Parameters.Add("$app", SqliteType.Text);
        var keyMapParameter = command.Parameters.Add("$keymap", SqliteType.Integer);
        var countsParameter = command.Parameters.Add("$counts", SqliteType.Blob);
        var totalParameter = command.Parameters.Add("$total", SqliteType.Integer);
        var foregroundParameter = command.Parameters.Add("$foreground", SqliteType.Integer);
        var distanceUpParameter = command.Parameters.Add("$distanceUp", SqliteType.Integer);
        var distanceDownParameter = command.Parameters.Add("$distanceDown", SqliteType.Integer);
        var updatedParameter = command.Parameters.Add("$updated", SqliteType.Integer);

        foreach (var row in rows)
        {
            startParameter.Value = row.BucketStartUtc;
            appParameter.Value = row.AppName;
            keyMapParameter.Value = CountVectorCodec.KeyMapVersion;
            countsParameter.Value = CountVectorCodec.Encode(row.Counts);
            totalParameter.Value = checked((long)row.TotalCount);
            foregroundParameter.Value = row.ForegroundMs;
            distanceUpParameter.Value = row.WheelDistanceUp;
            distanceDownParameter.Value = row.WheelDistanceDown;
            updatedParameter.Value = updatedAt;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// 应用列表：按应用汇总总输入、前台时长、活跃时长（只统计有输入的分钟）。
    /// 三种聚合一次扫完，避免列表与详情各查一遍。
    /// </summary>
    public async Task<IReadOnlyList<AppUsage>> QueryAppUsageAsync(
        long startUtc,
        long endUtc,
        CancellationToken cancellationToken = default)
    {
        ValidateRange(startUtc, endUtc);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT app_name,
                   COALESCE(SUM(total_count), 0),
                   COALESCE(SUM(foreground_ms), 0),
                   COALESCE(SUM(CASE WHEN total_count > 0 THEN foreground_ms ELSE 0 END), 0)
            FROM app_minute_buckets
            WHERE bucket_start_utc >= $start AND bucket_start_utc < $end
            GROUP BY app_name;
            """;
        command.Parameters.AddWithValue("$start", startUtc);
        command.Parameters.AddWithValue("$end", endUtc);

        var rows = new List<AppUsage>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new AppUsage(
                reader.GetString(0),
                checked((ulong)reader.GetInt64(1)),
                reader.GetInt64(2),
                reader.GetInt64(3)));
        }

        return rows;
    }

    /// <summary>单个应用在区间内的按键计数。没有十分钟汇总，跨度由界面限制在 90 天以内。</summary>
    public async Task<StatisticsAggregate> QueryAppAggregateAsync(
        string appName,
        long startUtc,
        long endUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(appName);
        ValidateRange(startUtc, endUtc);
        var totals = new ulong[KeyCatalog.Count];

        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT keymap_version, counts
            FROM app_minute_buckets
            WHERE app_name = $app
              AND bucket_start_utc >= $start AND bucket_start_utc < $end;
            """;
        command.Parameters.AddWithValue("$app", appName);
        command.Parameters.AddWithValue("$start", startUtc);
        command.Parameters.AddWithValue("$end", endUtc);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            ValidateKeyMapVersion(reader.GetInt32(0));
            AddCounts(totals, CountVectorCodec.Decode((byte[])reader[1]));
        }

        return new StatisticsAggregate(startUtc, endUtc, totals);
    }

    /// <summary>
    /// 多个应用在区间内的合并按键计数：一条 SQL 用参数化 IN 列表一次扫完，
    /// 不循环调 <see cref="QueryAppAggregateAsync"/>。空集合返回全零向量。
    /// 与单应用查询同样只扫分钟表，跨度由界面限制在 90 天以内。
    /// </summary>
    public async Task<StatisticsAggregate> QueryAppsAggregateAsync(
        IReadOnlyList<string> appNames,
        long startUtc,
        long endUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(appNames);
        ValidateRange(startUtc, endUtc);
        var totals = new ulong[KeyCatalog.Count];
        if (appNames.Count == 0)
        {
            return new StatisticsAggregate(startUtc, endUtc, totals);
        }

        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        // 参数名由程序生成（$app0、$app1…），应用名本身一律走参数，不拼进 SQL 文本。
        var parameterNames = new string[appNames.Count];
        for (var index = 0; index < appNames.Count; index++)
        {
            var name = $"$app{index}";
            parameterNames[index] = name;
            command.Parameters.AddWithValue(name, appNames[index]);
        }

        command.CommandText = $"""
            SELECT keymap_version, counts
            FROM app_minute_buckets
            WHERE app_name IN ({string.Join(", ", parameterNames)})
              AND bucket_start_utc >= $start AND bucket_start_utc < $end;
            """;
        command.Parameters.AddWithValue("$start", startUtc);
        command.Parameters.AddWithValue("$end", endUtc);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            ValidateKeyMapVersion(reader.GetInt32(0));
            AddCounts(totals, CountVectorCodec.Decode((byte[])reader[1]));
        }

        return new StatisticsAggregate(startUtc, endUtc, totals);
    }

    /// <summary>单个应用按本地时间的 24 小时分布（1440 个分钟槽位，与全局时段分布同构）。</summary>
    public async Task<ulong[]> QueryAppTimeOfDayAsync(
        string appName,
        long startUtc,
        long endUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(appName);
        ValidateRange(startUtc, endUtc);
        var totals = new ulong[1440];

        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT bucket_start_utc, total_count
            FROM app_minute_buckets
            WHERE app_name = $app
              AND bucket_start_utc >= $start AND bucket_start_utc < $end;
            """;
        command.Parameters.AddWithValue("$app", appName);
        command.Parameters.AddWithValue("$start", startUtc);
        command.Parameters.AddWithValue("$end", endUtc);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var local = DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(0)).ToLocalTime();
            var index = (local.Hour * 60) + local.Minute;
            totals[index] = checked(totals[index] + (ulong)reader.GetInt64(1));
        }

        return totals;
    }

    /// <summary>清空应用维度数据。只删这张表，全局统计一行不动。</summary>
    public async Task DeleteAppUsageAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction =
            (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await ExecuteNonQueryAsync(
            connection, transaction, "DELETE FROM app_minute_buckets;", cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>读取用户勾选进「打字场景」的应用集合（tag = typing）。只读本地标签，不碰统计。</summary>
    public async Task<IReadOnlySet<string>> GetTypingAppsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT app_name FROM app_tags WHERE tag = 'typing';";

        var apps = new HashSet<string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            apps.Add(reader.GetString(0));
        }

        return apps;
    }

    /// <summary>
    /// 勾选 / 取消勾选一个应用进入「打字场景」。勾选=插入一行，取消=删除该行。
    /// 只是用户主动分类的本地布尔元数据：不预置、不自动写、不影响任何采集与统计口径。
    /// </summary>
    public async Task SetTypingAppAsync(
        string appName,
        bool included,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(appName);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = included
            ? """
              INSERT INTO app_tags(app_name, tag) VALUES($app, 'typing')
              ON CONFLICT(app_name, tag) DO NOTHING;
              """
            : "DELETE FROM app_tags WHERE app_name = $app AND tag = 'typing';";
        command.Parameters.AddWithValue("$app", appName);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<StatisticsAggregate> QueryAggregateAsync(
        long startUtc,
        long endUtc,
        CancellationToken cancellationToken = default)
    {
        ValidateRange(startUtc, endUtc);
        var totals = new ulong[KeyCatalog.Count];
        var rollupStart = Math.Min(TimeBuckets.AlignUp(startUtc, TimeBuckets.TenMinuteSeconds), endUtc);
        var rollupEnd = Math.Max(TimeBuckets.AlignDown(endUtc, TimeBuckets.TenMinuteSeconds), rollupStart);

        await using var connection = await OpenConnectionAsync(cancellationToken);
        // 三条 SELECT 必须落在同一个读事务里：WAL 下读事务拿到一致快照且不阻塞写者；
        // 否则写线程可以在语句之间提交，把分钟表与十分钟汇总拼成新旧混合的结果。
        await using var transaction =
            (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await AccumulateRowsAsync(
            connection,
            transaction,
            "minute_buckets",
            startUtc,
            rollupStart,
            totals,
            cancellationToken);
        await AccumulateRowsAsync(
            connection,
            transaction,
            "rollup_10m",
            rollupStart,
            rollupEnd,
            totals,
            cancellationToken);
        await AccumulateRowsAsync(
            connection,
            transaction,
            "minute_buckets",
            rollupEnd,
            endUtc,
            totals,
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return new StatisticsAggregate(startUtc, endUtc, totals);
    }

    /// <summary>
    /// 汇总一个区间内的滚轮原始距离。
    ///
    /// 只扫分钟表，不走十分钟汇总：<c>rollup_10m</c> 是给时段分布用的派生表，只存次数，
    /// 没有距离列。距离的语义是「累计走了多远」，逐分钟求和是唯一正确的算法，
    /// 汇总表能省的那点 IO 不值得再维护一套并行的距离聚合。
    /// </summary>
    public async Task<WheelDistanceTotals> QueryWheelDistanceAsync(
        long startUtc,
        long endUtc,
        CancellationToken cancellationToken = default)
    {
        ValidateRange(startUtc, endUtc);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COALESCE(SUM(wheel_distance_up), 0), COALESCE(SUM(wheel_distance_down), 0)
            FROM minute_buckets
            WHERE bucket_start_utc >= $start AND bucket_start_utc < $end;
            """;
        command.Parameters.AddWithValue("$start", startUtc);
        command.Parameters.AddWithValue("$end", endUtc);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return default;
        }

        return new WheelDistanceTotals(reader.GetInt64(0), reader.GetInt64(1));
    }

    public async Task<StoredDataRange?> GetDataRangeAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT MIN(bucket_start_utc), MAX(bucket_start_utc) FROM minute_buckets;";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken) || reader.IsDBNull(0) || reader.IsDBNull(1))
        {
            return null;
        }

        return new StoredDataRange(reader.GetInt64(0), checked(reader.GetInt64(1) + TimeBuckets.MinuteSeconds));
    }

    public async Task<ulong> QueryTotalCountAsync(
        long? excludedBucketStartUtc = null,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        if (excludedBucketStartUtc is { } excludedBucket)
        {
            command.CommandText = "SELECT COALESCE(SUM(total_count), 0) FROM minute_buckets WHERE bucket_start_utc <> $excluded;";
            command.Parameters.AddWithValue("$excluded", excludedBucket);
        }
        else
        {
            command.CommandText = "SELECT COALESCE(SUM(total_count), 0) FROM minute_buckets;";
        }

        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is null or DBNull ? 0UL : checked((ulong)Convert.ToInt64(result, CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// 按「一天中的分钟位置」汇总输入次数：把区间内所有天的同一分钟相加，返回长度 1440 的数组。
    ///
    /// 时段条的粗细（每块几分钟）是纯展示选择，所以数据层只提供最细的一档，
    /// 由界面按需要聚合——换粒度不需要重新查库，也不会有第二种统计口径。
    /// </summary>
    public async Task<ulong[]> QueryTimeOfDayMinuteTotalsAsync(
        long startUtc,
        long endUtc,
        CancellationToken cancellationToken = default)
    {
        ValidateRange(startUtc, endUtc);
        var totals = new ulong[1440];

        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT bucket_start_utc, total_count
            FROM minute_buckets
            WHERE bucket_start_utc >= $start AND bucket_start_utc < $end;
            """;
        command.Parameters.AddWithValue("$start", startUtc);
        command.Parameters.AddWithValue("$end", endUtc);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var local = DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(0)).ToLocalTime();
            var index = (local.Hour * 60) + local.Minute;
            totals[index] = checked(totals[index] + (ulong)reader.GetInt64(1));
        }

        return totals;
    }

    public async Task<IReadOnlyList<TenMinuteBucketTotal>> QueryTenMinuteTotalsAsync(
        long startUtc,
        long endUtc,
        CancellationToken cancellationToken = default)
    {
        ValidateRange(startUtc, endUtc);
        var totals = new Dictionary<long, ulong>();
        var rollupStart = Math.Min(TimeBuckets.AlignUp(startUtc, TimeBuckets.TenMinuteSeconds), endUtc);
        var rollupEnd = Math.Max(TimeBuckets.AlignDown(endUtc, TimeBuckets.TenMinuteSeconds), rollupStart);

        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction =
            (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await AccumulateMinuteTotalsAsync(
            connection, transaction, startUtc, rollupStart, totals, cancellationToken);
        await AccumulateBucketTotalsAsync(
            connection,
            transaction,
            "rollup_10m",
            rollupStart,
            rollupEnd,
            totals,
            cancellationToken);
        await AccumulateMinuteTotalsAsync(
            connection, transaction, rollupEnd, endUtc, totals, cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return totals
            .OrderBy(pair => pair.Key)
            .Select(pair => new TenMinuteBucketTotal(pair.Key, pair.Value))
            .ToArray();
    }

    /// <summary>
    /// 按本地自然日汇总输入量与使用时长。
    ///
    /// 必须在分钟粒度上分组：使用时长定义为「有输入的分钟数」，十分钟汇总表会把它抹掉。
    /// 逐行读取而不是在 SQL 里按日期分组，是为了让跨夏令时的日期边界仍然按真实本地零点计算。
    /// </summary>
    public async Task<DailyUsageSummary> QueryDailyUsageAsync(
        long startUtc,
        long endUtc,
        TimeZoneInfo? timeZone = null,
        CancellationToken cancellationToken = default)
    {
        ValidateRange(startUtc, endUtc);
        var zone = timeZone ?? TimeZoneInfo.Local;
        var perDay = new Dictionary<DateOnly, DayAccumulator>();

        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT bucket_start_utc, total_count
            FROM minute_buckets
            WHERE bucket_start_utc >= $start AND bucket_start_utc < $end;
            """;
        command.Parameters.AddWithValue("$start", startUtc);
        command.Parameters.AddWithValue("$end", endUtc);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var total = checked((ulong)reader.GetInt64(1));
            var localTime = TimeZoneInfo.ConvertTime(
                DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(0)),
                zone);
            var date = DateOnly.FromDateTime(localTime.DateTime);

            if (!perDay.TryGetValue(date, out var accumulator))
            {
                accumulator = new DayAccumulator();
                perDay[date] = accumulator;
            }

            accumulator.Total = checked(accumulator.Total + total);
            if (total > 0)
            {
                accumulator.Minutes++;
            }

            accumulator.Hours[localTime.Hour] = checked(accumulator.Hours[localTime.Hour] + total);
        }

        // 没有任何输入的日子不会产生分钟行，但日均和使用时长要按自然日跨度算，
        // 否则「10 天里有 1 天在用」会被算成日均 = 当天输入 / 1。这里把区间内的空日补齐。
        var firstDate = LocalDate(startUtc, zone);
        var lastDate = LocalDate(endUtc - 1, zone);
        for (var date = firstDate; date <= lastDate; date = date.AddDays(1))
        {
            perDay.TryAdd(date, new DayAccumulator());
        }

        return DailyUsageSummary.From(perDay
            .OrderBy(pair => pair.Key)
            .Select(pair => new DailyUsage(
                pair.Key,
                pair.Value.Total,
                pair.Value.Minutes,
                pair.Value.Hours)));
    }

    /// <summary>逐日汇总的累加器；HourCounts 固定 24 项，避免每行都重建数组。</summary>
    private sealed class DayAccumulator
    {
        public ulong Total;
        public int Minutes;
        public readonly ulong[] Hours = new ulong[24];
    }

    private static DateOnly LocalDate(long utcSeconds, TimeZoneInfo zone) =>
        DateOnly.FromDateTime(
            TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeSeconds(utcSeconds), zone).DateTime);

    public async Task ExportCsvAsync(
        long startUtc,
        long endUtc,
        string destinationPath,
        CancellationToken cancellationToken = default)
    {
        ValidateRange(startUtc, endUtc);
        var fullDestinationPath = Path.GetFullPath(destinationPath);
        var destinationDirectory = Path.GetDirectoryName(fullDestinationPath)
            ?? throw new InvalidOperationException("导出路径缺少父目录。");
        Directory.CreateDirectory(destinationDirectory);
        var temporaryPath = fullDestinationPath + ".tmp-" + Guid.NewGuid().ToString("N");

        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT bucket_start_utc, keymap_version, counts
                FROM minute_buckets
                WHERE bucket_start_utc >= $start AND bucket_start_utc < $end
                ORDER BY bucket_start_utc;
                """;
            command.Parameters.AddWithValue("$start", startUtc);
            command.Parameters.AddWithValue("$end", endUtc);

            await using (var stream = new FileStream(
                temporaryPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 16 * 1024,
                useAsync: true))
            await using (var writer = new StreamWriter(
                stream,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: true)))
            {
                await writer.WriteLineAsync("minute_start_local,minute_start_utc,key_id,key_name,count");

                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    var minuteStart = reader.GetInt64(0);
                    ValidateKeyMapVersion(reader.GetInt32(1));
                    var counts = CountVectorCodec.Decode((byte[])reader[2]);
                    var localTime = DateTimeOffset.FromUnixTimeSeconds(minuteStart).ToLocalTime();

                    for (var keyIndex = 0; keyIndex < counts.Length; keyIndex++)
                    {
                        if (counts[keyIndex] == 0)
                        {
                            continue;
                        }

                        var key = KeyCatalog.Get((KeyId)keyIndex);
                        await writer.WriteLineAsync(string.Create(
                            CultureInfo.InvariantCulture,
                            $"{localTime:yyyy-MM-dd HH:mm},{minuteStart},{key.Id},{CsvEscape(key.DisplayName)},{counts[keyIndex]}"));
                    }
                }

                await writer.FlushAsync(cancellationToken);
            }

            File.Move(temporaryPath, fullDestinationPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    public async Task<string> CheckIntegrityAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        return await ExecuteScalarStringAsync(connection, "PRAGMA integrity_check;", cancellationToken);
    }

    public long GetStorageSizeBytes()
    {
        var total = 0L;
        foreach (var path in new[] { DatabasePath, DatabasePath + "-wal", DatabasePath + "-shm" })
        {
            if (File.Exists(path))
            {
                total = checked(total + new FileInfo(path).Length);
            }
        }

        return total;
    }

    public void Dispose() => SqliteConnection.ClearAllPools();

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            await ExecuteNonQueryAsync(connection, null, "PRAGMA busy_timeout=5000;", cancellationToken);
            await ExecuteNonQueryAsync(connection, null, "PRAGMA foreign_keys=ON;", cancellationToken);
            await ExecuteNonQueryAsync(connection, null, "PRAGMA synchronous=NORMAL;", cancellationToken);
            await ExecuteNonQueryAsync(connection, null, "PRAGMA wal_autocheckpoint=256;", cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private static async Task CreateSchemaAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        const string schema = """
            CREATE TABLE IF NOT EXISTS minute_buckets (
                bucket_start_utc INTEGER PRIMARY KEY CHECK(bucket_start_utc % 60 = 0),
                keymap_version INTEGER NOT NULL,
                counts BLOB NOT NULL,
                total_count INTEGER NOT NULL CHECK(total_count >= 0),
                updated_at_utc INTEGER NOT NULL
            ) WITHOUT ROWID;

            CREATE TABLE IF NOT EXISTS rollup_10m (
                bucket_start_utc INTEGER PRIMARY KEY CHECK(bucket_start_utc % 600 = 0),
                keymap_version INTEGER NOT NULL,
                counts BLOB NOT NULL,
                total_count INTEGER NOT NULL CHECK(total_count >= 0)
            ) WITHOUT ROWID;

            CREATE TABLE IF NOT EXISTS app_meta (
                name TEXT PRIMARY KEY,
                value TEXT NOT NULL
            ) WITHOUT ROWID;

            INSERT INTO app_meta(name, value) VALUES('schema_version', '1')
            ON CONFLICT(name) DO UPDATE SET value = excluded.value;
            PRAGMA user_version=1;
            """;
        await ExecuteNonQueryAsync(connection, transaction, schema, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task RebuildTenMinuteRollupAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long changedMinuteStart,
        CancellationToken cancellationToken)
    {
        var rollupStart = TimeBuckets.ToTenMinuteStart(changedMinuteStart);
        var rollupCounts = new ulong[KeyCatalog.Count];
        await using (var query = connection.CreateCommand())
        {
            query.Transaction = transaction;
            query.CommandText = """
                SELECT keymap_version, counts
                FROM minute_buckets
                WHERE bucket_start_utc >= $start AND bucket_start_utc < $end;
                """;
            query.Parameters.AddWithValue("$start", rollupStart);
            query.Parameters.AddWithValue("$end", rollupStart + TimeBuckets.TenMinuteSeconds);

            await using var reader = await query.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                ValidateKeyMapVersion(reader.GetInt32(0));
                AddCounts(rollupCounts, CountVectorCodec.Decode((byte[])reader[1]));
            }
        }

        var encodedCounts = new uint[KeyCatalog.Count];
        long total = 0;
        for (var index = 0; index < rollupCounts.Length; index++)
        {
            encodedCounts[index] = checked((uint)rollupCounts[index]);
            total = checked(total + encodedCounts[index]);
        }

        await using var upsert = connection.CreateCommand();
        upsert.Transaction = transaction;
        upsert.CommandText = """
            INSERT INTO rollup_10m (bucket_start_utc, keymap_version, counts, total_count)
            VALUES ($start, $keymap, $counts, $total)
            ON CONFLICT(bucket_start_utc) DO UPDATE SET
                keymap_version = excluded.keymap_version,
                counts = excluded.counts,
                total_count = excluded.total_count;
            """;
        upsert.Parameters.AddWithValue("$start", rollupStart);
        upsert.Parameters.AddWithValue("$keymap", CountVectorCodec.KeyMapVersion);
        upsert.Parameters.AddWithValue("$counts", CountVectorCodec.Encode(encodedCounts));
        upsert.Parameters.AddWithValue("$total", total);
        await upsert.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task AccumulateRowsAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string tableName,
        long startUtc,
        long endUtc,
        ulong[] destination,
        CancellationToken cancellationToken)
    {
        if (startUtc >= endUtc)
        {
            return;
        }

        if (tableName is not ("minute_buckets" or "rollup_10m"))
        {
            throw new ArgumentOutOfRangeException(nameof(tableName));
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            SELECT keymap_version, counts
            FROM {tableName}
            WHERE bucket_start_utc >= $start AND bucket_start_utc < $end;
            """;
        command.Parameters.AddWithValue("$start", startUtc);
        command.Parameters.AddWithValue("$end", endUtc);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            ValidateKeyMapVersion(reader.GetInt32(0));
            AddCounts(destination, CountVectorCodec.Decode((byte[])reader[1]));
        }
    }

    private static async Task AccumulateMinuteTotalsAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        long startUtc,
        long endUtc,
        Dictionary<long, ulong> destination,
        CancellationToken cancellationToken)
    {
        if (startUtc >= endUtc)
        {
            return;
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT bucket_start_utc, total_count
            FROM minute_buckets
            WHERE bucket_start_utc >= $start AND bucket_start_utc < $end;
            """;
        command.Parameters.AddWithValue("$start", startUtc);
        command.Parameters.AddWithValue("$end", endUtc);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var bucketStart = TimeBuckets.ToTenMinuteStart(reader.GetInt64(0));
            AddBucketTotal(destination, bucketStart, checked((ulong)reader.GetInt64(1)));
        }
    }

    private static async Task AccumulateBucketTotalsAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string tableName,
        long startUtc,
        long endUtc,
        Dictionary<long, ulong> destination,
        CancellationToken cancellationToken)
    {
        if (startUtc >= endUtc)
        {
            return;
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            SELECT bucket_start_utc, total_count
            FROM {tableName}
            WHERE bucket_start_utc >= $start AND bucket_start_utc < $end;
            """;
        command.Parameters.AddWithValue("$start", startUtc);
        command.Parameters.AddWithValue("$end", endUtc);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            AddBucketTotal(destination, reader.GetInt64(0), checked((ulong)reader.GetInt64(1)));
        }
    }

    private static void AddBucketTotal(Dictionary<long, ulong> destination, long bucketStart, ulong count)
    {
        destination.TryGetValue(bucketStart, out var existing);
        destination[bucketStart] = checked(existing + count);
    }

    private static void AddCounts(ulong[] destination, uint[] source)
    {
        if (destination.Length != source.Length)
        {
            throw new InvalidDataException("计数向量长度不一致。");
        }

        for (var index = 0; index < source.Length; index++)
        {
            destination[index] = checked(destination[index] + source[index]);
        }
    }

    private static void ValidateMinuteSnapshot(MinuteBucketSnapshot snapshot)
    {
        if (snapshot.BucketStartUtc % TimeBuckets.MinuteSeconds != 0)
        {
            throw new ArgumentException("分钟分段起点没有对齐到整分钟。", nameof(snapshot));
        }

        if (snapshot.Counts.Length != KeyCatalog.Count)
        {
            throw new ArgumentException("分钟分段计数向量长度不正确。", nameof(snapshot));
        }
    }

    private static void ValidateAppSnapshot(AppMinuteBucketSnapshot snapshot)
    {
        if (snapshot.BucketStartUtc % TimeBuckets.MinuteSeconds != 0)
        {
            throw new ArgumentException("应用分钟行没有对齐到整分钟。", nameof(snapshot));
        }

        if (snapshot.Counts.Length != KeyCatalog.Count)
        {
            throw new ArgumentException("应用分钟行的计数向量长度不正确。", nameof(snapshot));
        }

        if (string.IsNullOrWhiteSpace(snapshot.AppName) ||
            snapshot.AppName.Length > AppIdentity.MaxLength)
        {
            throw new ArgumentException("应用名不符合规范（空或超长）。", nameof(snapshot));
        }

        if (snapshot.ForegroundMs < 0)
        {
            throw new ArgumentException("应用前台时长不能为负。", nameof(snapshot));
        }
    }

    private static void ValidateRange(long startUtc, long endUtc)
    {
        if (startUtc % TimeBuckets.MinuteSeconds != 0 || endUtc % TimeBuckets.MinuteSeconds != 0)
        {
            throw new ArgumentException("查询范围必须对齐到整分钟。", nameof(startUtc));
        }

        if (endUtc <= startUtc)
        {
            throw new ArgumentException("结束时间必须晚于开始时间。", nameof(endUtc));
        }
    }

    private static void ValidateKeyMapVersion(int keyMapVersion)
    {
        if (keyMapVersion < CountVectorCodec.MinimumSupportedKeyMapVersion ||
            keyMapVersion > CountVectorCodec.KeyMapVersion)
        {
            throw new InvalidDataException($"不支持的 Key Map 版本：{keyMapVersion}。");
        }
    }

    private static string CsvEscape(string value) =>
        '"' + value.Replace("\"", "\"\"", StringComparison.Ordinal) + '"';

    private static async Task ExecuteNonQueryAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string commandText,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = commandText;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<long> ExecuteScalarLongAsync(
        SqliteConnection connection,
        string commandText,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = commandText;
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    private static async Task<string> ExecuteScalarStringAsync(
        SqliteConnection connection,
        string commandText,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = commandText;
        return Convert.ToString(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture)
            ?? string.Empty;
    }
}
