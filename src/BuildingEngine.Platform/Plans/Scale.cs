using System.Globalization;

namespace BuildingEngine.Platform.Plans;

/// <summary>A drawing scale 1:N, as given with an upload or by the architect.</summary>
public readonly record struct Scale(int Denominator)
{
    private const double MetersPerInch = 0.0254;

    /// <summary>Paper points (1/72 inch) to metres on site.</summary>
    public double MetersPerPoint => Denominator * MetersPerInch / 72;

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"1:{Denominator}");

    /// <summary>Reads "1:100", "1/100" or "100".</summary>
    public static bool TryParse(string? text, out Scale scale)
    {
        scale = default;
        var t = (text ?? string.Empty).Replace(" ", string.Empty, StringComparison.Ordinal);
        var colon = t.IndexOfAny([':', '/']);
        if (colon >= 0)
        {
            if (t[..colon] != "1")
            {
                return false;
            }

            t = t[(colon + 1)..];
        }

        if (int.TryParse(t, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n is >= 1 and <= 10_000)
        {
            scale = new Scale(n);
            return true;
        }

        return false;
    }
}

/// <summary>Body of <c>PUT /api/v1/plans/{id}/scale</c>.</summary>
public sealed record SetScaleRequest(string? Scale);
