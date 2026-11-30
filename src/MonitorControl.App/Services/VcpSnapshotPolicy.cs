using System;
using System.Collections.Generic;
using System.Linq;
using MonitorControl.Core.Models;

namespace MonitorControl.App.Services;

/// <summary>Defines when an initial VCP read batch is safe to publish as a complete snapshot.</summary>
public static class VcpSnapshotPolicy
{
    public static bool HasAllRequiredValues(
        IEnumerable<byte> requiredCodes,
        IReadOnlyDictionary<byte, VcpValue> values)
    {
        ArgumentNullException.ThrowIfNull(requiredCodes);
        ArgumentNullException.ThrowIfNull(values);

        var required = requiredCodes.Distinct().ToArray();
        return required.Length > 0 && required.All(values.ContainsKey);
    }
}
