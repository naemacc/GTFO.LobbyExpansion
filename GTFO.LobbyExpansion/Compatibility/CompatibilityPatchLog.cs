using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;

namespace GTFO.LobbyExpansion.Compatibility;

internal static class CompatibilityPatchLog
{
    private static readonly ConcurrentDictionary<string, Func<bool>> VerboseSettings = new();

    [Conditional("DEBUG")]
    internal static void Register(string patchName, Func<bool> isVerboseEnabled)
    {
        VerboseSettings[patchName] = isVerboseEnabled;
    }

    internal static bool IsEnabled(string patchName)
    {
        return VerboseSettings.TryGetValue(patchName, out var isVerboseEnabled) && isVerboseEnabled();
    }

    [Conditional("DEBUG")]
    internal static void Verbose(
        string patchName,
        [InterpolatedStringHandlerArgument(nameof(patchName))] ref CompatibilityPatchLogInterpolatedStringHandler message)
    {
        if (message.IsEnabled)
            L.Info($"[Compatibility:{patchName}] {message.ToStringAndClear()}");
    }
}

[InterpolatedStringHandler]
internal readonly ref struct CompatibilityPatchLogInterpolatedStringHandler
{
    private readonly StringBuilder? _message;

    internal bool IsEnabled { get; }

    public CompatibilityPatchLogInterpolatedStringHandler(
        int literalLength,
        int formattedCount,
        string patchName,
        out bool shouldAppend)
    {
        IsEnabled = CompatibilityPatchLog.IsEnabled(patchName);
        shouldAppend = IsEnabled;
        _message = IsEnabled ? new StringBuilder(literalLength) : null;
    }

    public void AppendLiteral(string value)
    {
        if (IsEnabled)
            _message!.Append(value);
    }

    public void AppendFormatted<T>(T value)
    {
        if (IsEnabled)
            AppendFormattedCore(value, 0, null);
    }

    public void AppendFormatted<T>(T value, string? format)
    {
        if (IsEnabled)
            AppendFormattedCore(value, 0, format);
    }

    public void AppendFormatted<T>(T value, int alignment)
    {
        if (IsEnabled)
            AppendFormattedCore(value, alignment, null);
    }

    public void AppendFormatted<T>(T value, int alignment, string? format)
    {
        if (IsEnabled)
            AppendFormattedCore(value, alignment, format);
    }

    public void AppendFormatted(string? value)
    {
        if (IsEnabled)
            AppendFormattedCore(value, 0, null);
    }

    public void AppendFormatted(string? value, int alignment)
    {
        if (IsEnabled)
            AppendFormattedCore(value, alignment, null);
    }

    public void AppendFormatted(string? value, int alignment, string? format)
    {
        if (IsEnabled)
            AppendFormattedCore(value, alignment, format);
    }

    private void AppendFormattedCore<T>(T value, int alignment, string? format)
    {
        string? text = value switch
        {
            null => null,
            IFormattable formattable => formattable.ToString(format, CultureInfo.CurrentCulture),
            _ => value.ToString()
        };

        if (alignment != 0)
        {
            int width = Math.Abs(alignment);
            if (text is null)
            {
                text = new string(' ', width);
            }
            else if (text.Length < width)
            {
                text = alignment > 0 ? text.PadLeft(width) : text.PadRight(width);
            }
        }

        _message!.Append(text);
    }

    internal string ToStringAndClear()
    {
        string result = _message!.ToString();
        _message.Clear();
        return result;
    }
}
