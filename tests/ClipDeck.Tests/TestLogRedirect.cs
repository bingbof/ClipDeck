using System.IO;
using System.Runtime.CompilerServices;
using ClipDeck.Core;

namespace ClipDeck.Tests;

/// <summary>
/// Keeps the test run out of the user's real ClipDeck log. Runs once, before any test.
/// </summary>
internal static class TestLogRedirect
{
    [ModuleInitializer]
    internal static void Init() =>
        Log.RedirectTo(Path.Combine(Path.GetTempPath(), "ClipDeckTests", "test-run.log"));
}
