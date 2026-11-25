namespace Nf10.Core.Models;


public sealed class SubtitleTrack
{

    public required string Url { get; init; }


    public string? Language { get; init; }


    public string? Label { get; init; }


    public bool IsDefault { get; init; }
}
