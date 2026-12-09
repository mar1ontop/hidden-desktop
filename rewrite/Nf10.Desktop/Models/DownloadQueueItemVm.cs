using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Nf10.Core.Models;

namespace Nf10.Desktop.Models;

public enum DownloadJobStatus
{
    Queued,
    WaitingForNetwork,
    Running,
    Paused,
    Completed,
    Failed,
    Canceled,
}


public sealed class DownloadQueueItemVm : INotifyPropertyChanged
{
    private DownloadJobStatus _status = DownloadJobStatus.Queued;
    private double _progress;
    private string _statusText = "Queued";
    private string? _lastError;
    private DateTime _updatedAtUtc = DateTime.UtcNow;

    public string JobId { get; init; } = Guid.NewGuid().ToString("N");
    public string Site { get; init; } = string.Empty;
    public string MangaId { get; init; } = string.Empty;
    public string MangaTitle { get; init; } = string.Empty;
    public string ChapterId { get; init; } = string.Empty;
    public string ChapterName { get; init; } = string.Empty;
    public string? CoverUrl { get; init; }
    public string Synopsis { get; init; } = string.Empty;
    public DateTime EnqueuedAtUtc { get; init; } = DateTime.UtcNow;


    public ChapterItem Chapter { get; init; } = new() { Id = string.Empty, Name = string.Empty };

    public MangaDetails Details { get; init; } = new() { Id = string.Empty, Title = string.Empty };

    public DownloadJobStatus Status
    {
        get => _status;
        set
        {
            if (SetField(ref _status, value))
            {
                UpdatedAtUtc = DateTime.UtcNow;
                OnPropertyChanged(nameof(IsActive));
                OnPropertyChanged(nameof(CanCancel));
                OnPropertyChanged(nameof(CanRetry));
            }
        }
    }

    public double Progress
    {
        get => _progress;
        set => SetField(ref _progress, Math.Clamp(value, 0, 1));
    }

    public string StatusText
    {
        get => _statusText;
        set => SetField(ref _statusText, value ?? string.Empty);
    }

    public string? LastError
    {
        get => _lastError;
        set => SetField(ref _lastError, value);
    }

    public DateTime UpdatedAtUtc
    {
        get => _updatedAtUtc;
        set => SetField(ref _updatedAtUtc, value);
    }

    public bool IsActive =>
        Status is DownloadJobStatus.Queued
            or DownloadJobStatus.WaitingForNetwork
            or DownloadJobStatus.Running
            or DownloadJobStatus.Paused;

    public bool CanCancel => IsActive;
    public bool CanRetry => Status is DownloadJobStatus.Failed or DownloadJobStatus.Canceled;
    public event PropertyChangedEventHandler? PropertyChanged;

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(name);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
