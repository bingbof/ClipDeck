using System;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using ClipDeck.Core;

namespace ClipDeck;

public partial class App : Application
{
    private const string InstanceMutexName = @"Local\ClipDeck.SingleInstance";

    private Mutex? _instanceMutex;
    private TrayApp? _tray;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // One capture pipeline per machine. A second instance would fight the first for the
        // buffer directory and the global hotkeys, so bow out instead.
        _instanceMutex = new Mutex(initiallyOwned: true, InstanceMutexName, out bool isFirst);
        if (!isFirst)
        {
            MessageBox.Show(
                "clipdeck is already running. look for the white dot in your system tray.",
                "clipdeck", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            Log.Error("Unhandled exception on a background thread",
                      args.ExceptionObject as Exception
                      ?? new Exception(args.ExceptionObject?.ToString() ?? "unknown"));

        Log.Info("---- ClipDeck starting ----");

        var settings = Settings.Load();
        ClipDeck.Export.PreviewAudio.ClearStaleTempFiles();

        if (!FFmpegLocator.Resolve(settings.FfmpegPath))
        {
            MessageBox.Show(
                "clipdeck needs ffmpeg and could not find it.\n\n" +
                "install it with:  winget install Gyan.FFmpeg\n" +
                "or drop ffmpeg.exe next to clipdeck.exe, then point settings at it.",
                "ffmpeg not found", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        bool startSilent = e.Args.Any(a =>
            a.Equals("--tray", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("/tray", StringComparison.OrdinalIgnoreCase));

        // "--editor [file]" opens the editor straight away, which also makes ClipDeck a
        // sensible "Open with" target for a clip.
        int editorArg = Array.FindIndex(e.Args, a =>
            a.Equals("--editor", StringComparison.OrdinalIgnoreCase));
        bool openEditor = editorArg >= 0;
        string? editorFile = openEditor && editorArg + 1 < e.Args.Length
                             && !e.Args[editorArg + 1].StartsWith('-')
            ? e.Args[editorArg + 1]
            : null;

        _tray = new TrayApp(settings);
        _tray.Start(showSettings: !startSilent && !openEditor);

        if (openEditor) _tray.ShowEditor(editorFile);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error("Unhandled exception on the UI thread", e.Exception);
        MessageBox.Show(
            "clipdeck hit an unexpected error:\n\n" + e.Exception.Message +
            "\n\ndetails are in:\n" + Log.Path_,
            "clipdeck", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Log.Info("---- ClipDeck exiting ----");
        _tray?.Dispose();
        try { _instanceMutex?.ReleaseMutex(); } catch { }
        _instanceMutex?.Dispose();
        base.OnExit(e);
    }
}
