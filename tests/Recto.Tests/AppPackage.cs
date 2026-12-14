using Recto.Tests;

namespace Recto.Services;

/// <summary>Keep the test assembly's AppState away from the user's settings and recent files.</summary>
internal static class AppPackage
{
    public static readonly TempFolder Scratch = new();
    public static string DataFolder => Scratch.Path;
}
