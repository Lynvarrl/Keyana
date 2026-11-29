namespace Keyana.Storage;

/// <summary>
/// 应用维度分钟桶的读写能力。和 <see cref="IMinuteBucketStore"/> 分开，
/// 是为了让 <see cref="StatisticsRecorder"/> 的既有测试不必为一个可选维度改签名：
/// 没有注入这个接口时，录制器就只写全局表。
/// </summary>
public interface IAppMinuteBucketStore
{
    /// <summary>读取某一分钟已有的应用行，用于重启后接着累计同一分钟。</summary>
    Task<IReadOnlyList<AppMinuteBucketSnapshot>> GetAppMinuteBucketsAsync(
        long bucketStartUtc,
        CancellationToken cancellationToken = default);

    /// <summary>整批覆盖写入同一分钟的应用行（事务内完成）。</summary>
    Task UpsertAppMinuteBucketsAsync(
        IReadOnlyList<AppMinuteBucketSnapshot> rows,
        CancellationToken cancellationToken = default);
}
