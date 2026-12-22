// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Diagnostics;

namespace LibreHaptics.Creator.Core.Transport
{
    /// <summary>
    /// Playhead transport controller for the timeline.
    /// </summary>
    public sealed class PlayheadTransport
    {
        private readonly Stopwatch _stopwatch = new();
        private float _timeOffsetMs;

        public event EventHandler<float>? PositionChanged;
        public event EventHandler? PlaybackStateChanged;

        public bool IsPlaying { get; private set; }
        public bool IsLooping { get; set; }
        
        private float _loopStartMs = 0.0f;
        public float LoopStartMs
        {
            get => _loopStartMs;
            set => _loopStartMs = Math.Clamp(value, 0.0f, Math.Max(0.0f, LoopEndMs - 1.0f));
        }

        private float _loopEndMs = 2000.0f;
        public float LoopEndMs
        {
            get => _loopEndMs;
            set => _loopEndMs = Math.Max(LoopStartMs + 1.0f, value);
        }

        private float _totalDurationMs = 2000.0f;
        public float TotalDurationMs
        {
            get => _totalDurationMs;
            set
            {
                bool wasFullDuration = Math.Abs(LoopEndMs - _totalDurationMs) < 0.1f;
                _totalDurationMs = Math.Max(1.0f, value);
                if (wasFullDuration || LoopEndMs > _totalDurationMs || Math.Abs(LoopEndMs - 1000.0f) < 0.1f || LoopEndMs <= LoopStartMs)
                {
                    LoopEndMs = _totalDurationMs;
                }
            }
        }

        private float ComputeTimeMsWithoutSideEffects()
        {
            if (!IsPlaying) return _timeOffsetMs;

            float elapsed = (float)_stopwatch.Elapsed.TotalMilliseconds;
            float current = _timeOffsetMs + elapsed;

            if (IsLooping && LoopEndMs > LoopStartMs)
            {
                if (current >= LoopEndMs)
                {
                    float loopSpan = LoopEndMs - LoopStartMs;
                    float over = (current - LoopStartMs) % loopSpan;
                    current = LoopStartMs + over;
                }
            }
            else if (current >= TotalDurationMs)
            {
                current = TotalDurationMs;
            }

            return current;
        }

        public float CurrentTimeMs
        {
            get
            {
                if (!IsPlaying) return _timeOffsetMs;

                float elapsed = (float)_stopwatch.Elapsed.TotalMilliseconds;
                float current = _timeOffsetMs + elapsed;

                if (IsLooping && LoopEndMs > LoopStartMs)
                {
                    if (current >= LoopEndMs)
                    {
                        float loopSpan = LoopEndMs - LoopStartMs;
                        float over = (current - LoopStartMs) % loopSpan;
                        current = LoopStartMs + over;
                        _timeOffsetMs = current;
                        _stopwatch.Restart();
                    }
                }
                else if (current >= TotalDurationMs)
                {
                    _timeOffsetMs = TotalDurationMs;
                    IsPlaying = false;
                    _stopwatch.Stop();
                    PlaybackStateChanged?.Invoke(this, EventArgs.Empty);
                    PositionChanged?.Invoke(this, _timeOffsetMs);
                    return _timeOffsetMs;
                }

                return current;
            }
            set
            {
                _timeOffsetMs = Math.Clamp(value, 0.0f, TotalDurationMs);
                if (IsPlaying)
                {
                    _stopwatch.Restart();
                }
                PositionChanged?.Invoke(this, _timeOffsetMs);
            }
        }

        public void Play()
        {
            if (IsPlaying) return;

            if (_timeOffsetMs >= TotalDurationMs)
            {
                _timeOffsetMs = 0.0f;
            }

            IsPlaying = true;
            _stopwatch.Restart();
            PlaybackStateChanged?.Invoke(this, EventArgs.Empty);
        }

        public void Pause()
        {
            if (!IsPlaying) return;

            _timeOffsetMs = ComputeTimeMsWithoutSideEffects();
            IsPlaying = false;
            _stopwatch.Stop();
            PlaybackStateChanged?.Invoke(this, EventArgs.Empty);
            PositionChanged?.Invoke(this, _timeOffsetMs);
        }

        public void Stop()
        {
            IsPlaying = false;
            _stopwatch.Stop();
            _timeOffsetMs = 0.0f;
            PlaybackStateChanged?.Invoke(this, EventArgs.Empty);
            PositionChanged?.Invoke(this, 0.0f);
        }

        public void TogglePlayPause()
        {
            if (IsPlaying) Pause();
            else Play();
        }
    }

    /// <summary>
    /// Timeline scrubbing engine with adaptive debouncing capped at 60 Hz.
    /// Protects IPC buffers and HAL modules from overload during rapid mouse dragging.
    /// </summary>
    public sealed class ScrubbingEngine
    {
        private readonly PlayheadTransport _transport;
        private readonly Stopwatch _throttleStopwatch = new();
        private const float ThrottleIntervalMs = 16.0f; // approx. 60 Hz

        public event EventHandler<float>? Scrubbed;

        private float? _pendingTimeMs;

        public ScrubbingEngine(PlayheadTransport transport)
        {
            _transport = transport ?? throw new ArgumentNullException(nameof(transport));
            _throttleStopwatch.Start();
        }

        public void OnScrub(float targetTimeMs, bool forceImmediate = false)
        {
            if (forceImmediate || _throttleStopwatch.ElapsedMilliseconds >= ThrottleIntervalMs)
            {
                _pendingTimeMs = null;
                _throttleStopwatch.Restart();
                _transport.CurrentTimeMs = targetTimeMs;
                Scrubbed?.Invoke(this, targetTimeMs);
            }
            else
            {
                _pendingTimeMs = targetTimeMs;
            }
        }

        public void FlushPending()
        {
            if (_pendingTimeMs.HasValue)
            {
                float target = _pendingTimeMs.Value;
                _pendingTimeMs = null;
                _throttleStopwatch.Restart();
                _transport.CurrentTimeMs = target;
                Scrubbed?.Invoke(this, target);
            }
        }
    }
}
