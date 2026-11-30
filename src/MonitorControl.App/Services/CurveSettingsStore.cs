using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using MonitorControl.App.Diagnostics;
using MonitorControl.Core.Abstractions;
using MonitorControl.Core.Models;
using MonitorControl.Core.Services;

namespace MonitorControl.App.Services;

/// <summary>
/// Stores one versioned curve document per monitor in the per-user application data area
/// (<c>%LOCALAPPDATA%\MonitorControl\Curves</c>). Writes are atomic (temp file + move) and the
/// store never throws for a damaged file.
///
/// A damaged file is reported as <see cref="CurveLoadStatus.Failed"/> rather than "no curve", and
/// a save that would replace such a file is refused with
/// <see cref="CurveSaveOutcome.BlockedByUnreadableDocument"/>. Both cases exist for one reason: the
/// file is the user's only copy of the anchors. Returning "no curve" made the caller create a
/// default curve and immediately write it over the broken one, which destroyed the anchors with no
/// trace. The raw bytes are also copied next to the original
/// (<c>curve-&lt;monitor&gt;.&lt;hash&gt;.corrupt-&lt;utc&gt;.json</c>) whenever a file turns out to be
/// unusable, so a hand-edited or partially written document can still be recovered by hand.
/// </summary>
/// <remarks>
/// The persisted file name is derived from the monitor's <see cref="MonitorId.Value"/> (the
/// display identity reported by the platform backend, e.g. "DisplayName|Index|Description"),
/// hashed for a stable file name; it does not rely on a bare enumeration index alone. Note that
/// <see cref="MonitorId"/> is documented as stable only within the current discovery session and
/// does not guarantee physical-device uniqueness across ports or between same-model displays, so
/// curve persistence is scoped to the current monitor identity and is not a cross-port,
/// cross-device guarantee. No broad change to the existing profiles schema is introduced by this
/// store.
///
/// Schema 2 adds the automatic recipe (<see cref="MonitorCurveSettings.Auto"/>) and per-curve
/// provenance. Schema 3 adds the legacy per-monitor <see cref="CurveDocument.AutoEnabled"/> field;
/// schemas 1 and 2 do not have that field. Schema 4 adds the separate automatic slots
/// (<see cref="CurveDocument.AutoBrightness"/> / <see cref="CurveDocument.AutoColorTemperature"/>).
/// Schema 5 adds <see cref="CurveDocument.Channels"/> for channels beyond the two historical ones.
///
/// Schema 6 makes <see cref="CurveDocument.AutoEnabled"/> the authoritative <strong>per-monitor</strong>
/// source mode. Documents written by schemas 1–5 are still accepted, but their mode is migrated to
/// <c>false</c> (the old app-level switch is not inherited by any monitor); anchors, recipe and
/// per-channel selections are preserved, and the caller persists the document back as schema 6. A
/// document with a <em>newer</em> schema version than this build understands is a failure, not a
/// corruption: it belongs to a newer version of the app and must survive untouched.
///
/// Schema 4 keeps the manual and the automatic curve for each channel in separate slots
/// (<see cref="CurveDocument.AutoBrightness"/> / <see cref="CurveDocument.AutoColorTemperature"/>),
/// so regenerating or dragging an automatic curve can no longer overwrite the manual anchors. A
/// schema 3 (or older) document has only one curve per channel, so it is split on load: anchors that
/// came from the automatic mode seed the automatic slot and the manual slot keeps a copy, because
/// that older format never stored a separate manual curve and dropping the shape would be a silent
/// data loss. The copy is a one-time cost of the upgrade, not an ongoing one.
/// </remarks>
public sealed class CurveSettingsStore : ICurveSettingsStore
{
    /// <summary>
    /// Schema 6: <see cref="CurveDocument.AutoEnabled"/> is the authoritative <strong>per-monitor</strong>
    /// automatic/manual source mode. Schemas 1–5 are still readable but are migrated with
    /// <c>AutoEnabled = false</c> (the old app-level switch is not inherited by any monitor); the
    /// caller persists the migrated document back as schema 6.
    /// </summary>
    public const int CurrentSchemaVersion = 6;

    /// <summary>Schema written before the automatic curve existed; still readable.</summary>
    public const int LegacySchemaVersion = 1;

    /// <summary>Schema that introduced the automatic recipe and per-curve provenance (the switch field arrived in schema 3).</summary>
    public const int AutoSchemaVersion = 2;

    /// <summary>Schema that introduced the legacy per-monitor switch field (schema 6 is authoritative).</summary>
    public const int LegacyAutoEnabledSchemaVersion = 3;

    /// <summary>Schema that split the manual and automatic curves into separate per-channel slots.</summary>
    public const int AutoSlotSchemaVersion = 4;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly string _directory;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public CurveSettingsStore(string? directory = null)
    {
        _directory = directory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MonitorControl", "Curves");
    }

    /// <inheritdoc />
    public async ValueTask<CurveLoadResult> LoadAsync(MonitorId monitorId, CancellationToken cancellationToken = default)
    {
        var identity = monitorId.Value;
        var path = GetCurvePath(identity);
        string raw;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(path)) return CurveLoadResult.Missing();

            try
            {
                raw = await File.ReadAllTextAsync(path, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                DiagnosticLog.Write("WARN", "curve.settings.load.failed",
                    $"monitor={identity}; file={Path.GetFileName(path)}; errorType={exception.GetType().Name}; message={exception.Message}");
                // The file may well be perfectly good; it just could not be opened right now. Nothing
                // proves it is damaged, so replacing it must not be offered.
                return CurveLoadResult.Failed($"read-failed:{exception.GetType().Name}", CurveLoadFailure.Unreadable);
            }
        }
        finally
        {
            _gate.Release();
        }

        var result = Parse(raw, identity);
        if (result.Status != CurveLoadStatus.Failed) return result;

        // 保留原件：损坏的文件是用户唯一的一份锚点数据，诊断日志说清位置后就不再动它。
        // 把"副本写成功了没有"带回给调用方：界面要据此决定是否敢说"另有一份 corrupt 副本"。
        // 只有确认是坏文档才留副本：更新的版本或别的显示器的文档是完好的，复制它没有意义。
        if (!result.CanRebuild) return result;

        var originalPreserved = PreserveUnusableDocument(path, result.FailureReason);
        return result with { OriginalPreserved = originalPreserved };
    }

    /// <inheritdoc />
    public ValueTask<CurveSaveResult> SaveAsync(MonitorCurveSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return WriteAsync(settings, replaceUnusableDocument: false, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<CurveSaveResult> ReplaceUnusableAsync(MonitorCurveSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return WriteAsync(settings, replaceUnusableDocument: true, cancellationToken);
    }

    /// <summary>
    /// Shared write path. <paramref name="replaceUnusableDocument"/> selects the recovery behavior:
    /// a normal save refuses to touch a file it cannot read, a replacement copies that file aside
    /// first and only then writes the new document over it.
    /// </summary>
    private async ValueTask<CurveSaveResult> WriteAsync(
        MonitorCurveSettings settings,
        bool replaceUnusableDocument,
        CancellationToken cancellationToken)
    {
        var identity = settings.MonitorIdentity;
        var document = new CurveDocument(
            CurrentSchemaVersion,
            identity,
            settings.ManualCurve(CurveControlKind.Brightness),
            settings.ManualCurve(CurveControlKind.ColorTemperature),
            settings.Auto,
            settings.AutoEnabled,
            settings.AutoSlot(CurveControlKind.Brightness),
            settings.AutoSlot(CurveControlKind.ColorTemperature),
            ExtraChannels(settings));

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        string? temporaryPath = null;
        try
        {
            Directory.CreateDirectory(_directory);
            var destination = GetCurvePath(identity);

            if (replaceUnusableDocument)
            {
                // 先留副本再替换：副本没写成就原样退出，绝不删掉用户唯一一份锚点数据。
                // 没有旧文件时没有可留的东西，直接按普通保存写入。
                if (File.Exists(destination))
                {
                    var probe = await ProbeAsync(destination, identity, cancellationToken).ConfigureAwait(false);

                    // 更新的版本或别的显示器的文档虽然读不懂，但内容是完好的，覆盖它等于替用户删掉
                    // 别人的数据。只有确认坏掉的文档才允许重建——这与界面是否给出按钮是同一个判定。
                    if (probe.Status == CurveLoadStatus.Failed && !probe.CanRebuild)
                    {
                        DiagnosticLog.Write("WARN", "curve.settings.replace.refused",
                            $"monitor={identity}; file={Path.GetFileName(destination)}; reason={probe.FailureReason}");
                        return new CurveSaveResult(CurveSaveOutcome.BlockedByUnreadableDocument, probe.FailureReason);
                    }

                    if (probe.Status == CurveLoadStatus.Failed &&
                        !PreserveUnusableDocument(destination, probe.FailureReason))
                    {
                        DiagnosticLog.Write("WARN", "curve.settings.replace.failed",
                            $"monitor={identity}; file={Path.GetFileName(destination)}; reason=preserve-failed");
                        return new CurveSaveResult(CurveSaveOutcome.Failed, "preserve-failed");
                    }
                }
            }
            // 已经存在却读不懂的文件绝不覆盖：宁可不写。覆盖会让用户最后一次手动恢复锚点的机会消失。
            else if (File.Exists(destination) &&
                     (await ProbeAsync(destination, identity, cancellationToken).ConfigureAwait(false)).Status == CurveLoadStatus.Failed)
            {
                DiagnosticLog.Write("WARN", "curve.settings.save.blocked",
                    $"monitor={identity}; file={Path.GetFileName(destination)}; reason=existing-document-unreadable");
                return new CurveSaveResult(CurveSaveOutcome.BlockedByUnreadableDocument, "existing-document-unreadable");
            }

            // 临时文件名带唯一后缀：进程内保存与另一进程（第二个实例）的保存不会撞同一个 .tmp，
            // 也不会出现"删掉别人的临时文件"或"读到半截 JSON"。
            temporaryPath = $"{destination}.{Guid.NewGuid():N}.tmp";
            await using (var stream = new FileStream(
                             temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true))
            {
                await JsonSerializer
                    .SerializeAsync(stream, document, JsonOptions, cancellationToken)
                    .ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            // 原子替换：先把新内容写满临时文件，再整体换上去，任何时刻读到的是完整旧文件或完整新文件。
            File.Move(temporaryPath, destination, overwrite: true);
            temporaryPath = null;
            return new CurveSaveResult(CurveSaveOutcome.Saved);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            // 清理失败的临时文件本身不能盖掉真正的失败原因，所以只在 finally 之后返回结果。
            var reason = $"save-failed:{exception.GetType().Name}";
            DiagnosticLog.Write("WARN", "curve.settings.save.failed",
                $"monitor={identity}; errorType={exception.GetType().Name}; message={exception.Message}");
            return new CurveSaveResult(CurveSaveOutcome.Failed, reason);
        }
        finally
        {
            if (temporaryPath is not null) TryDelete(temporaryPath);
            _gate.Release();
        }
    }

    /// <summary>
    /// Parses one document's text and decides whether it can be used for
    /// <paramref name="monitorIdentity"/>. Pure so that both the load path and the save path's
    /// safety probe reach the same verdict.
    ///
    /// Failures are split into two classes, because they demand opposite handling. <em>Damaged</em>
    /// documents (empty, malformed, missing a section) are offered for a rebuild. <em>Intact but
    /// unusable</em> ones — a newer schema, another monitor's identity — are never offered: they
    /// hold data this build simply does not understand, and "rebuild" would delete it.
    /// </summary>
    private static CurveLoadResult Parse(string raw, string monitorIdentity)
    {
        if (string.IsNullOrWhiteSpace(raw)) return CurveLoadResult.Failed("empty-document", CurveLoadFailure.Damaged);

        CurveDocument? document;
        try
        {
            document = JsonSerializer.Deserialize<CurveDocument>(raw, JsonOptions);
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException)
        {
            DiagnosticLog.Write("WARN", "curve.settings.load.failed",
                $"monitor={monitorIdentity}; reason=malformed-json; errorType={exception.GetType().Name}");
            return CurveLoadResult.Failed($"malformed-json:{exception.GetType().Name}", CurveLoadFailure.Damaged);
        }

        if (document is null) return CurveLoadResult.Failed("empty-document", CurveLoadFailure.Damaged);

        // 高于 CurrentSchemaVersion 是更新版本的 app 写的文档——那不是损坏，覆盖它等于降级并丢数据。
        // 低于 LegacySchemaVersion 是更早、不认识的格式，同样是读不懂而不是坏掉，一并保留。
        if (document.SchemaVersion < LegacySchemaVersion || document.SchemaVersion > CurrentSchemaVersion)
        {
            DiagnosticLog.Write("WARN", "curve.settings.load.unsupported-version",
                $"monitor={monitorIdentity}; schemaVersion={document.SchemaVersion}; supported={CurrentSchemaVersion}");
            return CurveLoadResult.Failed($"unsupported-version:{document.SchemaVersion}", CurveLoadFailure.Unsupported);
        }

        if (!string.Equals(document.MonitorIdentity, monitorIdentity, StringComparison.Ordinal))
        {
            DiagnosticLog.Write("WARN", "curve.settings.load.identity-mismatch",
                $"monitor={monitorIdentity}; storedIdentity={document.MonitorIdentity}");
            return CurveLoadResult.Failed($"identity-mismatch:{document.MonitorIdentity}", CurveLoadFailure.Unsupported);
        }

        // 反序列化对缺失的可空性不敏感：字段缺了会得到 null，而不是报错，所以这里显式判一次。
        // Points 也必须判：一棵没有锚点列表的 CurveSettings 能反序列化成功（非空注解不参与
        // STJ 校验），随后被当成"没有锚点的曲线"加载、再被原样写回去，用户保存的锚点就没了。
        if (document.Brightness is null || document.ColorTemperature is null ||
            document.Brightness.Points is null || document.ColorTemperature.Points is null)
        {
            DiagnosticLog.Write("WARN", "curve.settings.load.failed",
                $"monitor={monitorIdentity}; reason=incomplete-document");
            return CurveLoadResult.Failed("incomplete-document", CurveLoadFailure.Damaged);
        }

        // Schema 6 is the authoritative per-monitor source mode. Schemas 1–5 are migrated to false:
        // the old app-level switch must not be inherited by any monitor, while every anchor, recipe and
        // per-channel selection is preserved. `migrated` tells the caller to persist the document back
        // as schema 6; a failed migration write keeps the original file untouched and is logged.
        var hasAuto = document.SchemaVersion >= AutoSchemaVersion;
        var auto = hasAuto ? document.Auto : null;
        var migrated = document.SchemaVersion < CurrentSchemaVersion;
        var autoEnabled = !migrated && document.AutoEnabled;

        // 自动曲线槽的可空性同样不参与 STJ 校验：槽在、曲线却是 null 时必须当作残缺文档，
        // 否则界面会拿一条空曲线去显示，并把这份残缺内容原样写回。
        if (document.AutoBrightness is { Curve: null } || document.AutoColorTemperature is { Curve: null })
        {
            DiagnosticLog.Write("WARN", "curve.settings.load.failed",
                $"monitor={monitorIdentity}; reason=incomplete-auto-slot");
            return CurveLoadResult.Failed("incomplete-auto-slot", CurveLoadFailure.Damaged);
        }

        CurveAutoSlot? autoBrightness;
        CurveAutoSlot? autoColorTemperature;
        CurveSettings brightness = document.Brightness;
        CurveSettings colorTemperature = document.ColorTemperature;
        if (document.SchemaVersion >= AutoSlotSchemaVersion)
        {
            autoBrightness = document.AutoBrightness;
            autoColorTemperature = document.AutoColorTemperature;
        }
        else
        {
            // 迁移：旧文档每条通道只有一条曲线，没有独立的手动曲线。来源是 AutoSolar 且自动开关
            // 打开时，这条只能进自动槽，同时复制一份进手动槽——否则丢掉这份形状就是静默的数据丢失
            // （复制只发生这一次）；自动开关关闭或来源本来就是 Manual 时，它就是手动曲线，自动槽留空
            // （null = 从未生成），等用户下次开启自动模式时再真正生成。
            (autoBrightness, brightness) = SplitLegacySlot(document.Brightness, autoEnabled);
            (autoColorTemperature, colorTemperature) = SplitLegacySlot(document.ColorTemperature, autoEnabled);
        }

        // 两个必填通道是文件格式里最老的部分，先按通道名放进同一张表，后面的通道走同一条路。
        var stored = new Dictionary<CurveControlKind, CurveChannelDocument>
        {
            [CurveControlKind.Brightness] = new(brightness, autoBrightness),
            [CurveControlKind.ColorTemperature] = new(colorTemperature, autoColorTemperature),
        };

        if (document.Channels is { } extraChannels)
        {
            foreach (var (name, channel) in extraChannels)
            {
                // 名字不认识，说明文档里有本版本没有的通道。更高的 schema 已经在上面被拦掉了，走到
                // 这里只有一种可能：文档被别的工具改过。覆盖它等于丢掉那些锚点，所以按残缺文档处理。
                if (!Enum.TryParse<CurveControlKind>(name, out var kind) ||
                    LegacyPrimaryChannels.Contains(kind))
                {
                    DiagnosticLog.Write("WARN", "curve.settings.load.failed",
                        $"monitor={monitorIdentity}; reason=unknown-channel; channel={name}");
                    return CurveLoadResult.Failed($"unknown-channel:{name}", CurveLoadFailure.Damaged);
                }

                // 与必填通道同一条规则：槽在、曲线却是 null 时按残缺文档处理，否则界面会拿一条空曲线
                // 去显示，并把这份残缺内容原样写回。
                if (channel.Manual.Points is null || channel.Auto is { Curve: null })
                {
                    DiagnosticLog.Write("WARN", "curve.settings.load.failed",
                        $"monitor={monitorIdentity}; reason=incomplete-channel; channel={name}");
                    return CurveLoadResult.Failed($"incomplete-channel:{name}", CurveLoadFailure.Damaged);
                }

                stored[kind] = channel;
            }
        }

        // 槽位顺序跟随 CurveChannels.All：界面与调度器都按这个顺序遍历，文件里的顺序不影响显示。
        // 描述器已登记、文档里却没有的通道（本版本新增，旧文件自然没有）补一个空槽，否则曲线页
        // 遍历描述器表时会因为缺一个槽位而整页打不开。
        var slots = new List<CurveChannelSlot>(CurveChannels.All.Count);
        foreach (var channel in CurveChannels.All)
        {
            slots.Add(stored.TryGetValue(channel.Kind, out var data)
                ? new CurveChannelSlot(channel.Kind, data.Manual, data.Auto)
                : new CurveChannelSlot(channel.Kind, CurveSettings.Create(false, 0)));
        }

        return CurveLoadResult.Loaded(
            new MonitorCurveSettings(document.MonitorIdentity, slots, auto, autoEnabled),
            migrated,
            document.SchemaVersion);
    }

    /// <summary>
    /// Splits one channel of a pre-schema-4 document into its automatic slot and its manual curve.
    /// A channel that was not running on the automatic curve keeps its anchors as the manual curve and
    /// gets no automatic slot at all.
    /// </summary>
    private static (CurveAutoSlot? Auto, CurveSettings Manual) SplitLegacySlot(CurveSettings stored, bool autoEnabled)
    {
        if (stored.Source != CurveSource.AutoSolar || !autoEnabled)
        {
            return (null, stored.Source == CurveSource.AutoSolar
                ? new CurveSettings(stored.IsEnabled, stored.BaseValue, stored.Points, CurveSource.Manual)
                : stored);
        }

        // 手动槽保留启用状态与基准值，锚点形状与自动槽相同：这是旧格式能给出的最好近似。
        var manual = new CurveSettings(stored.IsEnabled, stored.BaseValue, stored.Points, CurveSource.Manual);
        return (new CurveAutoSlot(Selected: true, stored), manual);
    }

    /// <summary>
    /// Re-reads the file at <paramref name="path"/> and reports how it resolves for
    /// <paramref name="monitorIdentity"/>. An unreadable file is reported as a damaged document, so
    /// a save is refused rather than overwriting data the store could not read back.
    /// </summary>
    private async ValueTask<CurveLoadResult> ProbeAsync(string path, string monitorIdentity, CancellationToken cancellationToken)
    {
        string raw;
        try
        {
            raw = await File.ReadAllTextAsync(path, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            DiagnosticLog.Write("WARN", "curve.settings.save.blocked",
                $"monitor={monitorIdentity}; file={Path.GetFileName(path)}; reason=unreadable; errorType={exception.GetType().Name}");
            return CurveLoadResult.Failed($"unreadable:{exception.GetType().Name}", CurveLoadFailure.Unreadable);
        }

        return Parse(raw, monitorIdentity);
    }

    /// <summary>
    /// Copies the raw bytes of an unusable document to a sidecar file so the user can recover it by
    /// hand. Best effort: a failure here is logged and never changes the outcome. Returns whether a
    /// copy exists afterwards, which is what the UI uses to decide whether it may claim the anchors
    /// were kept.
    ///
    /// The sidecar name is derived from the document's content, not from the clock. A load happens
    /// every time a monitor is selected or rescanned, so a timestamped copy turned one damaged file
    /// into a new copy per rescan — an ever-growing pile of identical files. With a content hash the
    /// second and later loads of the same bytes find their copy already there and write nothing,
    /// while genuinely different damage still gets its own file.
    /// </summary>
    private static bool PreserveUnusableDocument(string path, string? failureReason)
    {
        string raw;
        try
        {
            raw = File.ReadAllText(path, Encoding.UTF8);
        }
        catch (Exception exception)
        {
            DiagnosticLog.Write("WARN", "curve.settings.preserve.failed",
                $"file={Path.GetFileName(path)}; stage=read; reason={failureReason}; errorType={exception.GetType().Name}");
            return false;
        }

        var preserved = GetPreservedPath(path, raw);
        if (File.Exists(preserved)) return true;

        try
        {
            File.WriteAllText(preserved, raw, Utf8NoBom);
            DiagnosticLog.Write("WARN", "curve.settings.preserved",
                $"file={Path.GetFileName(path)}; preserved={Path.GetFileName(preserved)}; reason={failureReason}");
            return true;
        }
        catch (Exception exception)
        {
            DiagnosticLog.Write("WARN", "curve.settings.preserve.failed",
                $"file={Path.GetFileName(path)}; stage=write; reason={failureReason}; errorType={exception.GetType().Name}; message={exception.Message}");
            return false;
        }
    }

    private static string GetPreservedPath(string path, string content)
    {
        var directory = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(directory)) directory = ".";
        var stem = Path.GetFileNameWithoutExtension(path);
        // 8 hex digits of FNV-1a over the content: short enough to read, wide enough that two
        // different damaged documents never share a sidecar in practice.
        return Path.Combine(directory, $"{stem}.corrupt-{StableHash(content):X8}.json");
    }

    /// <summary>Best-effort removal of a leftover temporary file; never throws.</summary>
    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception)
        {
            DiagnosticLog.Write("WARN", "curve.settings.temp.cleanup.failed",
                $"path={path}; errorType={exception.GetType().Name}; message={exception.Message}");
        }
    }

    private string GetCurvePath(string monitorIdentity) => Path.Combine(_directory, MakeFileName(monitorIdentity));

    private static string MakeFileName(string monitorIdentity)
    {
        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        var safe = new string((monitorIdentity ?? string.Empty)
            .Select(character => invalid.Contains(character) ? '_' : character)
            .ToArray()).Trim('.', ' ');
        if (safe.Length > 60) safe = safe[..60];
        if (string.IsNullOrWhiteSpace(safe)) safe = "monitor";
        return $"curve-{safe}-{StableHash(monitorIdentity ?? string.Empty):X8}.json";
    }

    /// <summary>FNV-1a, stable across processes so a monitor keeps one file between launches.</summary>
    private static uint StableHash(string value)
    {
        unchecked
        {
            const uint offsetBasis = 2166136261;
            const uint prime = 16777619;
            var hash = offsetBasis;
            foreach (var character in value)
            {
                hash ^= character;
                hash *= prime;
            }

            return hash;
        }
    }

    /// <summary>
    /// On-disk shape. Schema 4 keeps <see cref="Brightness"/>/<see cref="ColorTemperature"/> as the
    /// manual curves and adds one automatic slot per channel; the two extra members are optional so a
    /// schema 4 file written before a channel was ever generated still parses. Schema 5 adds
    /// <see cref="Channels"/>, which carries every channel beyond those two under its
    /// <see cref="CurveControlKind"/> name, so a new channel needs no new member here. Schema 6 makes
    /// <see cref="AutoEnabled"/> the authoritative per-monitor source mode.
    /// </summary>
    private sealed record CurveDocument(
        int SchemaVersion,
        string MonitorIdentity,
        CurveSettings Brightness,
        CurveSettings ColorTemperature,
        CurveAutoSettings? Auto = null,
        bool AutoEnabled = false,
        CurveAutoSlot? AutoBrightness = null,
        CurveAutoSlot? AutoColorTemperature = null,
        IReadOnlyDictionary<string, CurveChannelDocument>? Channels = null);

    /// <summary>One channel's stored curves inside <see cref="CurveDocument.Channels"/>.</summary>
    private sealed record CurveChannelDocument(CurveSettings Manual, CurveAutoSlot? Auto = null);

    /// <summary>
    /// Collects the channels that have no dedicated member in <see cref="CurveDocument"/>, keyed by
    /// channel name. Returns null when there are none, so the common two-channel document keeps its
    /// exact previous shape.
    /// </summary>
    private static IReadOnlyDictionary<string, CurveChannelDocument>? ExtraChannels(MonitorCurveSettings settings)
    {
        Dictionary<string, CurveChannelDocument>? extra = null;
        foreach (var channel in CurveChannels.All)
        {
            if (LegacyPrimaryChannels.Contains(channel.Kind)) continue;

            extra ??= new Dictionary<string, CurveChannelDocument>(StringComparer.Ordinal);
            extra[channel.Kind.ToString()] = new(
                settings.ManualCurve(channel.Kind),
                settings.AutoSlot(channel.Kind));
        }

        return extra;
    }

    /// <summary>
    /// The two channels that have owned a dedicated JSON field since schema 1. Every other channel
    /// lives in <see cref="CurveDocument.Channels"/>, so adding a channel never edits this store.
    /// </summary>
    private static readonly HashSet<CurveControlKind> LegacyPrimaryChannels =
    [
        CurveControlKind.Brightness,
        CurveControlKind.ColorTemperature,
    ];
}