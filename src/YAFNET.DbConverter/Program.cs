// Copyright (c) 2026-2027 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.UI;

using Avalonia;

using Serilog;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        LogFile.Open();
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        Log.CloseAndFlush();
    }

    /// <summary>
    /// Configures Avalonia. The XAML previewer also looks for this method.
    /// </summary>
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont().LogToTrace();
}
