using Microsoft.Win32;
using System.ComponentModel;
using System.Windows;

namespace SwitchSaveAssistant.App.Localization;

public static class AppThemeService
{
	private static string _theme = "System";
	private static bool _listening;

	private static void UpdateCardSurface()
	{
		var app = Application.Current;
		if (app is null || app.Dispatcher.HasShutdownStarted)
			return;

		var useLight = !SystemParameters.HighContrast &&
			(_theme == "Light" || (_theme == "System" && IsSystemLight()));
		var styleKey = useLight ? "AssistantCardLightStyle" : "AssistantCardNativeStyle";
		var style = app.Resources[styleKey];
		if (!ReferenceEquals(app.Resources["AssistantCardSurfaceStyle"], style))
			app.Resources["AssistantCardSurfaceStyle"] = style;
	}

	private static bool IsSystemLight()
	{
		try
		{
			using var key = Registry.CurrentUser.OpenSubKey(
				@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
			return key?.GetValue("AppsUseLightTheme") is int value && value == 1;
		}
		catch (Exception ex) when (ex is UnauthorizedAccessException or
			System.Security.SecurityException or System.IO.IOException)
		{
			// If the preference cannot be read, keep the native theme surface.
			return false;
		}
	}

	private static void QueueSurfaceUpdate()
	{
		var dispatcher = Application.Current?.Dispatcher;
		if (dispatcher is not null && !dispatcher.HasShutdownStarted)
			_ = dispatcher.BeginInvoke(new Action(UpdateCardSurface));
	}

	private static void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
		=> QueueSurfaceUpdate();

	private static void OnSystemParameterChanged(object? sender, PropertyChangedEventArgs e)
	{
		if (e.PropertyName == nameof(SystemParameters.HighContrast))
			QueueSurfaceUpdate();
	}

	private static void OnExit(object? sender, ExitEventArgs e)
	{
		SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
		SystemParameters.StaticPropertyChanged -= OnSystemParameterChanged;
		_listening = false;
	}

	public static string Normalize(
		string? theme
	)
	{
		return theme switch
			{
				"Light" =>
					"Light",

				"Dark" =>
					"Dark",

				_ =>
					"System"
			};
	}

	public static void Apply(
		string? theme
	)
	{
		var normalized =
			Normalize(
				theme
			);

#pragma warning disable WPF0001
		Application.Current.ThemeMode =
			normalized switch
				{
					"Light" =>
						ThemeMode.Light,

					"Dark" =>
						ThemeMode.Dark,

					_ =>
						ThemeMode.System
				};
#pragma warning restore WPF0001

		_theme = normalized;
		UpdateCardSurface();
		if (!_listening)
		{
			SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
			SystemParameters.StaticPropertyChanged += OnSystemParameterChanged;
			Application.Current.Exit += OnExit;
			_listening = true;
		}
	}
}
