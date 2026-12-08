namespace RetroBat.Api.Infrastructure;

internal static class NativePresentationPolicy
{
    internal static bool Allows(ApiExposeOptions? options, string view)
    {
        if (options is not { TestMode.Enabled: false, EsController: { Enabled: true, NativePresentation.Enabled: true } es }
            || string.Equals(es.Backend, "dry-run", StringComparison.OrdinalIgnoreCase))
            return false;

        var settings = es.NativePresentation;
        return view switch
        {
            "world-scoring" => settings.WorldScoring,
            "multiplayer" => settings.Multiplayer,
            "adventure" => settings.Adventure,
            "challenges" => settings.Challenges,
            "scenes" => settings.Scenes,
            "choices" => settings.Choices,
            "notifications" => settings.Notifications,
            "theme-data" => settings.ThemeData,
            _ => false
        };
    }
}
