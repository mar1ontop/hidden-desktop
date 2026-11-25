namespace Nf10.Desktop.Services.Ambient;


internal sealed class PanelTextureCrossfade
{
    internal const double CrossfadeSeconds = 3.20;

    public string? CurrentUrl { get; private set; }
    public string? NextUrl { get; private set; }
    public double Blend { get; private set; }
    public bool IsCrossfading { get; private set; }

    private double _elapsedSeconds;

    public bool HasCommittedTexture => !string.IsNullOrWhiteSpace(CurrentUrl);

    public void Begin(string pageUrl)
    {
        NextUrl = pageUrl;
        Blend = 0.0;
        _elapsedSeconds = 0.0;
        IsCrossfading = true;
    }


    public string? Advance(double dtSeconds)
    {
        if (!IsCrossfading || NextUrl is null)
            return null;

        _elapsedSeconds = Math.Min(
            CrossfadeSeconds,
            _elapsedSeconds + Math.Max(0.0, AmbientColorEngine.SanitizeFinite(dtSeconds, 0.0)));
        Blend = AmbientColorEngine.Smoothstep01(_elapsedSeconds / CrossfadeSeconds);
        if (_elapsedSeconds < CrossfadeSeconds)
            return null;

        var completed = NextUrl;
        CurrentUrl = completed;
        NextUrl = null;
        Blend = 0.0;
        _elapsedSeconds = 0.0;
        IsCrossfading = false;
        return completed;
    }

    public void Reset()
    {
        CurrentUrl = null;
        NextUrl = null;
        Blend = 0.0;
        _elapsedSeconds = 0.0;
        IsCrossfading = false;
    }
}
