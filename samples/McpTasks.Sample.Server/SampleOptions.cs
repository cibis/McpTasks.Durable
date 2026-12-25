namespace McpTasks.Sample.Server;

/// <summary>The settings of the sample itself, from the configuration section <c>Sample</c>.</summary>
/// <remarks>REF-002</remarks>
internal sealed class SampleOptions
{
    /// <summary>The name in logs, tool results and instance labels. Default: the machine name.</summary>
    public string? InstanceName { get; set; }

    /// <summary>The Data Protection application name. It must be the same on every instance.</summary>
    public string DataProtectionApplicationName { get; set; } = "mcp-tasks-sample";

    /// <summary>
    /// Takes the task owner from the <c>X-Sample-Owner</c> header, without any authentication. For
    /// tests and local use only. When false, the library's default applies and, as the sample
    /// configures no authentication, every task call is refused.
    /// </summary>
    public bool TrustOwnerHeader { get; set; }

    /// <summary>Serves the library's metrics as JSON at <c>/sample/metrics</c>.</summary>
    public bool ExposeMetrics { get; set; }

    /// <summary>
    /// Seconds to wait for the SQL Server database before the server starts serving (a serverless
    /// database that auto-paused needs up to about a minute to resume). 0 (default) = off; valid 0..600.
    /// SQL Server only; never applies to <c>migrate</c> or <c>prestop</c>.
    /// </summary>
    /// <remarks>REF-043</remarks>
    public int DatabaseWaitSeconds { get; set; }

    /// <summary>
    /// Section <c>Sample:BusyMarker</c>: the scale-to-zero busy marker. Off unless
    /// <see cref="BusyMarkerOptions.StorageAccount"/> is not blank.
    /// </summary>
    /// <remarks>REF-046, REF-047</remarks>
    public BusyMarkerOptions BusyMarker { get; set; } = new();

    /// <summary>Settings of the busy marker.</summary>
    /// <remarks>REF-046, REF-047</remarks>
    internal sealed class BusyMarkerOptions
    {
        /// <summary>The Storage account name (3 to 24 lowercase letters and digits). Blank = off.</summary>
        /// <remarks>REF-046</remarks>
        public string? StorageAccount { get; set; }

        /// <summary>The queue name (3 to 63 lowercase letters, digits and single dashes). Default <c>busy</c>.</summary>
        /// <remarks>REF-046</remarks>
        public string? QueueName { get; set; }
    }
}
