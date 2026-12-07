using MonitorControl.Core.Abstractions;

namespace MonitorControl.Core.Settings;

/// <summary>
/// 按 <see cref="SettingKind"/> 分发到已注册写入器。新增设置类别只需注册写入器，
/// 不需要改动协调器或仲裁器。
/// </summary>
public sealed class SettingWriteDispatcher : ISettingWriteDispatcher
{
    private readonly IReadOnlyDictionary<SettingKind, ISettingWriter> _writers;

    public SettingWriteDispatcher(IEnumerable<ISettingWriter> writers)
    {
        ArgumentNullException.ThrowIfNull(writers);
        _writers = writers.ToDictionary(writer => writer.Kind);
    }

    public Task<SettingWriteResult> DispatchAsync(
        SettingKey key,
        SettingSource source,
        SettingValue value,
        CancellationToken cancellationToken = default)
    {
        if (!_writers.TryGetValue(key.SettingId.Kind, out var writer))
        {
            return Task.FromResult(SettingWriteResult.Failed(
                $"没有注册 {key.SettingId.Kind} 的写入器。"));
        }

        return writer.WriteAsync(key, source, value, cancellationToken);
    }
}