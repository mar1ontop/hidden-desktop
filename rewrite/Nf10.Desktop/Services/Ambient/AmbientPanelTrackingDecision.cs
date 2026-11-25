namespace Nf10.Desktop.Services.Ambient;


internal readonly record struct AmbientPanelTrackingDecision(
    string? CurrentUrl,
    string? NextUrl,
    string? NextNextUrl,
    double CurrentRelevance,
    double CurrentVisibleFraction,
    double NextVisibleFraction,
    double DistanceToNextPixels,
    int Direction,
    bool CurrentChanged);
