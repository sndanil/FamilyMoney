using FamilyMoney.Updates;

namespace FamilyMoney.Configuration;

/// <summary>Мост между локальным appsettings и общим кодом обновлений.</summary>
public sealed class GlobalConfigurationUpdatePreferences(IGlobalConfiguration configuration)
    : IUpdatePreferences
{
    public UpdateConfiguration Get()
    {
        var root = configuration.Get();
        return root.Updates ??= new UpdateConfiguration();
    }

    public void Save(UpdateConfiguration updateConfiguration)
    {
        var root = configuration.Get();
        root.Updates = updateConfiguration;
        configuration.Save(root);
    }
}
