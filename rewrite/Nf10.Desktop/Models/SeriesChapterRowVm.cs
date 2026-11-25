using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using Nf10.Core.Models;

namespace Nf10.Desktop.Models;


public sealed class SeriesChapterRowVm : INotifyPropertyChanged
{
    private bool _isDownloaded;
    private bool _isDownloading;
    private bool _hideDownloadAction;
    private bool _isRead;
    private string _progressText = string.Empty;
    private string _readProgressText = string.Empty;
    private string _readProgressToolTip = string.Empty;
    private bool _isSkeleton;

    public SeriesChapterRowVm(ChapterItem chapter, string title, string releaseText, string badgeText)
    {
        Chapter = chapter;
        Title = title;
        ReleaseText = releaseText;
        BadgeText = badgeText;
    }

    private SeriesChapterRowVm()
    {
        Chapter = new ChapterItem { Id = string.Empty, Name = string.Empty };
        Title = string.Empty;
        ReleaseText = string.Empty;
        BadgeText = string.Empty;
        _isSkeleton = true;
    }

    public static SeriesChapterRowVm CreateSkeleton() => new();

    public ChapterItem Chapter { get; }
    public string Title { get; }
    public string ReleaseText { get; }
    public string BadgeText { get; }

    public bool IsSkeleton
    {
        get => _isSkeleton;
        private set => SetField(ref _isSkeleton, value);
    }

    public bool IsDownloaded
    {
        get => _isDownloaded;
        set
        {
            if (!SetField(ref _isDownloaded, value))
            {
                return;
            }

            OnPropertyChanged(nameof(ShowDownloadIcon));
            OnPropertyChanged(nameof(ShowCheckIcon));
            OnPropertyChanged(nameof(ShowProgressText));
            OnPropertyChanged(nameof(DownloadToolTip));
        }
    }

    public bool IsDownloading
    {
        get => _isDownloading;
        set
        {
            if (!SetField(ref _isDownloading, value))
            {
                return;
            }

            OnPropertyChanged(nameof(ShowDownloadIcon));
            OnPropertyChanged(nameof(ShowCheckIcon));
            OnPropertyChanged(nameof(ShowProgressText));
            OnPropertyChanged(nameof(DownloadToolTip));
        }
    }

    public string ProgressText
    {
        get => _progressText;
        set => SetField(ref _progressText, value ?? string.Empty);
    }


    public string ReadProgressText
    {
        get => _readProgressText;
        set
        {
            if (!SetField(ref _readProgressText, value ?? string.Empty))
            {
                return;
            }

            OnPropertyChanged(nameof(ShowReadProgressBadge));
        }
    }

    public string ReadProgressToolTip
    {
        get => _readProgressToolTip;
        set => SetField(ref _readProgressToolTip, value ?? string.Empty);
    }

    public bool IsRead
    {
        get => _isRead;
        set
        {
            if (SetField(ref _isRead, value))
            {
                OnPropertyChanged(nameof(RowOpacity));
            }
        }
    }

    public double RowOpacity => _isRead ? 0.52 : 1.0;

    public bool ShowReadProgressBadge => !_isSkeleton && !string.IsNullOrWhiteSpace(_readProgressText);


    public bool HideDownloadAction
    {
        get => _hideDownloadAction;
        set
        {
            if (!SetField(ref _hideDownloadAction, value))
            {
                return;
            }

            OnPropertyChanged(nameof(ShowDownloadIcon));
            OnPropertyChanged(nameof(DownloadToolTip));
        }
    }

    public bool ShowDownloadIcon => !_isSkeleton && !_hideDownloadAction && !_isDownloaded && !_isDownloading;
    public bool ShowCheckIcon => !_isSkeleton && _isDownloaded;
    public bool ShowProgressText => !_isSkeleton && _isDownloading;

    public string DownloadToolTip =>
        _isDownloaded ? "Downloaded" :
        _isDownloading ? "Downloading…" :
        "Download";

    public Visibility SkeletonVisibility => _isSkeleton ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ContentVisibility => _isSkeleton ? Visibility.Collapsed : Visibility.Visible;

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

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
}
