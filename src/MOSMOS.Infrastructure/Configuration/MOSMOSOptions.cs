using MOSMOS.Models;

namespace MOSMOS.Infrastructure.Configuration;

/// <summary>Binds the "MOSMOS" section of appsettings.json. This supplies defaults, not the persisted user settings.</summary>
public sealed class MOSMOSOptions
{
    public const string SectionName = "MOSMOS";

    /// <summary>Null when the section is absent, in which case <see cref="AppSettingsDefaults.Create"/> is used.</summary>
    public AppSettings? Settings { get; set; }
}
