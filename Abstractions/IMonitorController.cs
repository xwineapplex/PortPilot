using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace PortPilot_Project.Abstractions;

/// <summary>
/// Enumerate DDC/CI monitors and switch monitor input sources.
/// </summary>
public interface IMonitorController : IDisposable
{
    Task<IReadOnlyList<MonitorInfo>> GetMonitorsAsync(CancellationToken cancellationToken = default);
    Task SetInputSourceAsync(string monitorId, ushort sourceCode, CancellationToken cancellationToken = default);
}
