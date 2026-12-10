using SimpleAppHub.Services;

namespace SimpleAppHub.Tests;

internal static class TestHost
{
    // Reopened windows and fresh installer instances share only this fixture's menu.
    internal static string MenuDirectory(string sandbox) => Path.Combine(sandbox, "test-applications");

    internal static AppInstaller Installer(string sandbox) => new(new AppMenuShortcuts(MenuDirectory(sandbox)));

    internal static MainWindow Window(string settingsFile, HttpMessageHandler handler, HttpMessageHandler? icons = null) =>
        new(settingsFile, handler, installer: Installer(Path.GetDirectoryName(settingsFile)!), iconHandler: icons ?? new NoIcons());

    private sealed class NoIcons : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
    }
}
