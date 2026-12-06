using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using SweetFtp.Core.Transfers;
using SweetFtp.Core.Utilities;

namespace SweetFtp.App.ViewModels;

/// <summary>Splits the queue's jobs into Queued / Failed / Successful lists and computes totals.</summary>
public sealed partial class TransfersViewModel : ObservableObject
{
    private readonly TransferQueue _queue;

    public TransfersViewModel(TransferQueue queue)
    {
        _queue = queue;
        queue.Jobs.CollectionChanged += OnJobsChanged;
    }

    public ObservableCollection<TransferJob> Queued { get; } = [];

    public ObservableCollection<TransferJob> Failed { get; } = [];

    public ObservableCollection<TransferJob> Completed { get; } = [];

    [ObservableProperty]
    public partial string QueuedHeader { get; set; } = "Queued";

    [ObservableProperty]
    public partial string FailedHeader { get; set; } = "Failed";

    [ObservableProperty]
    public partial string CompletedHeader { get; set; } = "Successful";

    [ObservableProperty]
    public partial double OverallProgress { get; set; }

    [ObservableProperty]
    public partial string SummaryText { get; set; } = "Idle";

    [ObservableProperty]
    public partial bool HasWork { get; set; }

    [ObservableProperty]
    public partial bool IsPaused { get; set; }

    /// <summary>Recomputes speed, ETA and progress (called on a timer).</summary>
    public void RefreshTotals()
    {
        long total = 0;
        long done = 0;
        double speed = 0;
        var active = 0;
        foreach (var job in Queued)
        {
            total += job.TotalBytes;
            done += job.TransferredBytes;
            if (job.IsActive)
            {
                active++;
                speed += job.BytesPerSecond;
            }
        }

        IsPaused = _queue.IsPaused;
        HasWork = Queued.Count > 0;
        OverallProgress = total > 0 ? done * 100.0 / total : 0;
        if (Queued.Count == 0)
        {
            SummaryText = Failed.Count > 0 ? $"Idle · {Failed.Count} failed" : "Idle";
            return;
        }

        var eta = SpeedMeter.EstimateRemaining(total, done, speed);
        SummaryText = IsPaused
            ? $"Paused · {Queued.Count} queued · {SizeFormatter.Format(total - done)} left"
            : $"{active} active · {Queued.Count - active} waiting · {SizeFormatter.FormatSpeed(speed)} · {SizeFormatter.Format(total - done)} left · ETA {SizeFormatter.FormatDuration(eta)}";
    }

    private void OnJobsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            Queued.Clear();
            Failed.Clear();
            Completed.Clear();
            foreach (var job in _queue.Jobs)
            {
                Track(job);
            }
        }
        else
        {
            foreach (TransferJob job in e.OldItems ?? Array.Empty<TransferJob>())
            {
                job.PropertyChanged -= OnJobPropertyChanged;
                Queued.Remove(job);
                Failed.Remove(job);
                Completed.Remove(job);
            }

            foreach (TransferJob job in e.NewItems ?? Array.Empty<TransferJob>())
            {
                Track(job);
            }
        }

        UpdateHeaders();
    }

    private void Track(TransferJob job)
    {
        job.PropertyChanged += OnJobPropertyChanged;
        Place(job);
    }

    private void OnJobPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TransferJob.Status) && sender is TransferJob job)
        {
            Place(job);
            UpdateHeaders();
        }
    }

    private void Place(TransferJob job)
    {
        var target = job.Status switch
        {
            TransferStatus.Completed or TransferStatus.Skipped => Completed,
            TransferStatus.Failed or TransferStatus.Cancelled => Failed,
            _ => Queued,
        };

        foreach (var list in new[] { Queued, Failed, Completed })
        {
            if (list != target)
            {
                list.Remove(job);
            }
        }

        if (!target.Contains(job))
        {
            if (target == Queued)
            {
                target.Add(job);
            }
            else
            {
                target.Insert(0, job); // newest first
            }
        }
    }

    private void UpdateHeaders()
    {
        QueuedHeader = Queued.Count > 0 ? $"Queued ({Queued.Count})" : "Queued";
        FailedHeader = Failed.Count > 0 ? $"Failed ({Failed.Count})" : "Failed";
        CompletedHeader = Completed.Count > 0 ? $"Successful ({Completed.Count})" : "Successful";
    }
}
