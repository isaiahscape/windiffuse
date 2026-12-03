using System;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace DiffuseWindows
{
    public sealed class MediaStateSnapshot
    {
        public bool HasSession;
        public bool IsPlaying;
        public string Title = "";
        public string Artist = "";
        public string Album = "";
        public long DurationMs;
        public string SourceApp = "";
        public Bitmap AlbumArt;
    }

    /// <summary>Playback position reported by SMTC; extrapolate with <see cref="PositionAt"/>.</summary>
    public sealed class MediaTimelineSnapshot
    {
        public bool HasSession;
        public bool IsPlaying;
        public long PositionMs;
        public DateTime UpdatedUtc;
        public double Rate = 1.0;
        public long DurationMs;

        public long PositionAt(DateTime nowUtc)
        {
            if (!IsPlaying || UpdatedUtc == DateTime.MinValue) return PositionMs;
            double elapsedMs = Math.Max(0.0, (nowUtc - UpdatedUtc).TotalMilliseconds);
            long pos = PositionMs + (long)(elapsedMs * (Rate > 0 ? Rate : 1.0));
            return DurationMs > 0 ? Math.Min(pos, DurationMs) : pos;
        }
    }

    internal sealed class MediaSessionWatcher : IDisposable
    {
        private readonly DispatcherQueue _dispatcher;
        private readonly Action<MediaStateSnapshot> _onChanged;
        private readonly Action<MediaTimelineSnapshot> _onTimeline;
        private readonly Timer _pollTimer;

        private GlobalSystemMediaTransportControlsSessionManager _manager;
        private GlobalSystemMediaTransportControlsSession _currentSession;
        private string _lastTrackKey = "";
        private string _lastTimelineKey = "";
        private DateTime _lastTimelineObservedUtc = DateTime.MinValue;
        private int _refreshInFlight;
        private bool _disposed;

        public MediaSessionWatcher(DispatcherQueue dispatcher, Action<MediaStateSnapshot> onChanged, Action<MediaTimelineSnapshot> onTimeline = null)
        {
            _dispatcher = dispatcher;
            _onChanged = onChanged;
            _onTimeline = onTimeline;
            _pollTimer = new Timer(delegate { TriggerRefresh(); }, null, Timeout.Infinite, Timeout.Infinite);
        }

        public async void Start()
        {
            try
            {
                _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask();
                if (_disposed || _manager == null) return;

                _manager.CurrentSessionChanged += OnCurrentSessionChanged;
                HookSession(_manager.GetCurrentSession());
                _pollTimer.Change(1200, 1200);
                TriggerRefresh();
            }
            catch (Exception ex)
            {
                AppLogger.Error("SMTC Start failed", ex);
            }
        }

        private void OnCurrentSessionChanged(GlobalSystemMediaTransportControlsSessionManager sender, CurrentSessionChangedEventArgs args)
        {
            if (_disposed) return;
            HookSession(sender.GetCurrentSession());
            TriggerRefresh();
        }

        private void HookSession(GlobalSystemMediaTransportControlsSession session)
        {
            if (_currentSession == session) return;

            if (_currentSession != null)
            {
                try
                {
                    _currentSession.MediaPropertiesChanged -= OnSessionChanged;
                    _currentSession.PlaybackInfoChanged -= OnSessionChanged;
                    _currentSession.TimelinePropertiesChanged -= OnSessionChanged;
                }
                catch { }
            }

            _currentSession = session;
            if (_currentSession != null)
            {
                _currentSession.MediaPropertiesChanged += OnSessionChanged;
                _currentSession.PlaybackInfoChanged += OnSessionChanged;
                _currentSession.TimelinePropertiesChanged += OnSessionChanged;
            }
        }

        private void OnSessionChanged(GlobalSystemMediaTransportControlsSession sender, object args)
        {
            if (!_disposed) TriggerRefresh();
        }

        private void TriggerRefresh()
        {
            if (_disposed || _manager == null) return;
            if (Interlocked.Exchange(ref _refreshInFlight, 1) == 1) return;

            Task.Run(async delegate
            {
                try
                {
                    GlobalSystemMediaTransportControlsSession session = _manager.GetCurrentSession();
                    HookSession(session);

                    if (session == null)
                    {
                        EmitTimelineIfChanged(new MediaTimelineSnapshot(), "none");
                        EmitIfChanged(new MediaStateSnapshot { HasSession = false, IsPlaying = false }, "none");
                        return;
                    }

                    var playbackInfo = session.GetPlaybackInfo();
                    bool playing = playbackInfo != null &&
                                   playbackInfo.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;

                    var props = await session.TryGetMediaPropertiesAsync().AsTask();
                    string title = props != null && props.Title != null ? props.Title : "";
                    string artist = props != null && props.Artist != null ? props.Artist : "";
                    string album = props != null && props.AlbumTitle != null ? props.AlbumTitle : "";
                    string sourceApp = session.SourceAppUserModelId ?? "";
                    bool hasThumb = props != null && props.Thumbnail != null;

                    long durationMs = EmitTimeline(session, playbackInfo, playing, title);

                    string key = sourceApp + "|" + playing + "|" + title + "|" + artist + "|" + album + "|" + hasThumb;
                    if (key == _lastTrackKey)
                    {
                        return;
                    }

                    Bitmap art = null;
                    if (hasThumb)
                    {
                        art = await LoadThumbnailAsync(props.Thumbnail);
                    }

                    var snap = new MediaStateSnapshot
                    {
                        HasSession = true,
                        IsPlaying = playing,
                        Title = title,
                        Artist = artist,
                        Album = album,
                        DurationMs = durationMs,
                        SourceApp = sourceApp,
                        AlbumArt = art
                    };

                    if (hasThumb && art == null)
                    {
                        key = sourceApp + "|" + playing + "|" + title + "|" + artist + "|" + album + "|pending";
                    }

                    EmitIfChanged(snap, key);
                }
                catch
                {
                }
                finally
                {
                    Interlocked.Exchange(ref _refreshInFlight, 0);
                }
            });
        }

        /// <summary>Reads SMTC timeline properties and publishes them when they change. Returns the duration.</summary>
        private long EmitTimeline(
            GlobalSystemMediaTransportControlsSession session,
            GlobalSystemMediaTransportControlsSessionPlaybackInfo playbackInfo,
            bool playing,
            string title)
        {
            try
            {
                GlobalSystemMediaTransportControlsSessionTimelineProperties tl = session.GetTimelineProperties();
                if (tl == null) return 0;
                long durationMs = (long)Math.Max(0.0, (tl.EndTime - tl.StartTime).TotalMilliseconds);
                long positionMs = (long)Math.Max(0.0, (tl.Position - tl.StartTime).TotalMilliseconds);
                double rate = playbackInfo != null && playbackInfo.PlaybackRate.HasValue ? playbackInfo.PlaybackRate.Value : 1.0;
                if (rate <= 0) rate = 1.0;
                DateTime lastUpdated = tl.LastUpdatedTime.UtcDateTime;

                string key = title + "|" + playing + "|" + positionMs + "|" + lastUpdated.Ticks + "|" +
                             rate.ToString("R", System.Globalization.CultureInfo.InvariantCulture) + "|" + durationMs;
                DateTime now = DateTime.UtcNow;
                if (key != _lastTimelineKey)
                {
                    // Some players report no (or a bogus) update time; anchor to when we first saw the value.
                    _lastTimelineObservedUtc = (lastUpdated.Year < 2000 || lastUpdated > now.AddSeconds(5)) ? now : lastUpdated;
                }
                EmitTimelineIfChanged(new MediaTimelineSnapshot
                {
                    HasSession = true,
                    IsPlaying = playing,
                    PositionMs = positionMs,
                    UpdatedUtc = _lastTimelineObservedUtc,
                    Rate = rate,
                    DurationMs = durationMs
                }, key);
                return durationMs;
            }
            catch
            {
                return 0;
            }
        }

        private void EmitTimelineIfChanged(MediaTimelineSnapshot snap, string newKey)
        {
            if (_disposed || _onTimeline == null || newKey == _lastTimelineKey) return;
            _lastTimelineKey = newKey;
            if (_dispatcher != null)
            {
                _dispatcher.TryEnqueue(delegate
                {
                    if (!_disposed) _onTimeline(snap);
                });
            }
            else
            {
                _onTimeline(snap);
            }
        }

        private void EmitIfChanged(MediaStateSnapshot snap, string newKey)
        {
            if (_disposed || newKey == _lastTrackKey)
            {
                if (snap.AlbumArt != null) snap.AlbumArt.Dispose();
                return;
            }
            _lastTrackKey = newKey;

            if (_dispatcher != null)
            {
                _dispatcher.TryEnqueue(delegate
                {
                    if (!_disposed)
                    {
                        _onChanged(snap);
                    }
                    else if (snap.AlbumArt != null)
                    {
                        snap.AlbumArt.Dispose();
                    }
                });
            }
            else if (!_disposed)
            {
                _onChanged(snap);
            }
        }

        private static async Task<Bitmap> LoadThumbnailAsync(IRandomAccessStreamReference thumbRef)
        {
            try
            {
                using (IRandomAccessStreamWithContentType winrtStream = await thumbRef.OpenReadAsync().AsTask())
                using (Stream netStream = winrtStream.AsStreamForRead())
                using (var mem = new MemoryStream())
                {
                    await netStream.CopyToAsync(mem);
                    mem.Position = 0;
                    using (var raw = new Bitmap(mem))
                    {
                        return new Bitmap(raw);
                    }
                }
            }
            catch
            {
                return null;
            }
        }

        public void Dispose()
        {
            _disposed = true;
            _pollTimer.Dispose();
            if (_manager != null)
            {
                try { _manager.CurrentSessionChanged -= OnCurrentSessionChanged; } catch { }
            }
            if (_currentSession != null)
            {
                try
                {
                    _currentSession.MediaPropertiesChanged -= OnSessionChanged;
                    _currentSession.PlaybackInfoChanged -= OnSessionChanged;
                    _currentSession.TimelinePropertiesChanged -= OnSessionChanged;
                }
                catch { }
            }
        }
    }
}
