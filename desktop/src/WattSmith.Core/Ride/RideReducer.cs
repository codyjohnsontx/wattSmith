using System.Collections.Immutable;

namespace WattSmith.Core.Ride;

// The whole ride state machine, ported from src/lib/ride/engine/reducer.ts:
//   idle -> ready          trainer connected (the workout is loaded at creation)
//   ready -> idle          trainer lost before the start
//   ready -> riding        start
//   riding -> paused       pause | trainer lost | cadence 0 for AutoPauseAfterMs
//   paused -> riding       resume | trainer back after a trainer pause | pedaling after an auto-pause
//   riding|paused -> finished   timeline end | stop | skip past the last segment
//   any -> aborted         discard
// Events that do not apply to the current status leave the state unchanged apart
// from clearing TrainerCommands.
public static class RideReducer
{
    public static RideState Create(ImmutableList<RideSegment> timeline, double ftp, EngineOptions? options = null) =>
        new() { Options = options ?? new(), Timeline = timeline, Ftp = ftp };

    public static RideState Reduce(RideState state, RideEvent rideEvent)
    {
        if (state.Status == RideStatus.Aborted) return state with { TrainerCommands = [] };

        var nowMs = rideEvent.NowMs;
        var next = AdvanceClock(state with { TrainerCommands = [] }, nowMs);
        next = rideEvent switch
        {
            TickEvent => next,
            SampleEvent e => HandleSample(next, e.Sample, nowMs),
            CommandEvent e => HandleCommand(next, e.Command, nowMs),
            FtpBiasEvent e => HandleBias(next, e.Percent),
            ErgModeEvent e => HandleErgMode(next, e.Enabled),
            TrainerStatusEvent e => HandleTrainerStatus(next, e.Status),
            _ => throw new ArgumentException($"Unknown ride event {rideEvent.GetType().Name}.", nameof(rideEvent)),
        };

        next = CheckAutoPause(next, nowMs);
        return RefreshOpenRow(ApplyErgPolicy(next, nowMs));
    }

    public static RideTarget? CurrentTarget(RideState state) =>
        Targets.At(state.Timeline, state.ElapsedMs, state.FtpBiasPercent);

    private static bool IsActive(RideState state) => state.Status is RideStatus.Riding or RideStatus.Paused;

    private static RecorderSnapshot Snapshot(RideState state)
    {
        var target = CurrentTarget(state);
        var inErgSegment = target?.Segment.ErgEnabled ?? false;
        // Free-ride segments have no target, so none is recorded.
        return new(
            inErgSegment ? target!.Watts : null,
            target?.Segment.Index,
            state.ErgEnabled && inErgSegment,
            state.Status == RideStatus.Paused);
    }

    // Time comes only from event timestamps. Deltas accumulate while active and are
    // clamped so a stalled app or a sleeping laptop cannot jump the workout.
    private static RideState AdvanceClock(RideState state, double nowMs)
    {
        if (!IsActive(state) || state.LastTickMs is not { } lastTickMs) return state;

        var rawDelta = Math.Max(0, nowMs - lastTickMs);
        var delta = Math.Min(rawDelta, state.Options.MaxTickGapMs);
        var next = state with
        {
            Warnings = rawDelta > state.Options.MaxTickGapMs
                ? state.Warnings.Add(new(state.RideMs, rawDelta))
                : state.Warnings,
            LastTickMs = Math.Max(lastTickMs, nowMs),
            RideMs = state.RideMs + delta,
            ElapsedMs = state.Status == RideStatus.Riding ? state.ElapsedMs + delta : state.ElapsedMs,
        };

        var durationMs = Timeline.DurationMs(next.Timeline);
        if (next.Status == RideStatus.Riding && next.ElapsedMs >= durationMs)
        {
            return Finish(next with { ElapsedMs = durationMs });
        }
        return next with { Recorder = Recorder.Advance(next.Recorder, next.RideMs, Snapshot(next)) };
    }

    private static RideState Finish(RideState state)
    {
        var recorder = Recorder.Complete(Recorder.Advance(state.Recorder, state.RideMs, Snapshot(state)), state.RideMs);
        return ReleaseTrainer(state with { Status = RideStatus.Finished, PauseReason = null, Recorder = recorder });
    }

    // A row describes the ride at the start of its second. An event that lands
    // exactly on that start (a pause, skip, back, bias or ERG change) belongs to the
    // row; an event later in the second shows from the next row.
    private static RideState RefreshOpenRow(RideState state)
    {
        if (!IsActive(state) || state.Recorder.Bucket is not { } bucket || bucket.Second * 1000.0 != state.RideMs) return state;
        return state with { Recorder = state.Recorder with { Bucket = bucket with { Snapshot = Snapshot(state) } } };
    }

    // Commands the trainer's ERG mode when it differs from what was last sent.
    // Turning ERG on clears the last target so the current one follows at once.
    private static RideState SetTrainerErgMode(RideState state, bool enabled)
    {
        if (state.TrainerErgMode == enabled || state.TrainerStatus != TrainerStatus.Connected) return state;
        return state with
        {
            TrainerErgMode = enabled,
            TrainerCommands = state.TrainerCommands.Add(new SetErgModeCommand(enabled)),
            Erg = enabled ? new() : state.Erg,
        };
    }

    // Drops the trainer to the low pause target instead of 0 W, re-entering ERG
    // first if a free-ride segment had turned it off.
    private static RideState ReleaseTrainer(RideState state)
    {
        if (!state.ErgEnabled || state.TrainerStatus != TrainerStatus.Connected) return state;
        var watts = state.Options.PauseTargetWatts;
        var inErg = SetTrainerErgMode(state, true);
        return inErg with
        {
            TrainerCommands = inErg.TrainerCommands.Add(new SetTargetPowerCommand(watts)),
            Erg = new(watts, state.LastTickMs),
        };
    }

    private static RideState Pause(RideState state, PauseReason reason)
    {
        var paused = state with { Status = RideStatus.Paused, PauseReason = reason, ZeroCadenceSinceMs = null };
        return reason == PauseReason.Trainer ? paused : ReleaseTrainer(paused);
    }

    private static RideState Resume(RideState state)
    {
        if (state.TrainerStatus != TrainerStatus.Connected) return state;
        var riding = state with
        {
            Status = RideStatus.Riding,
            PauseReason = null,
            ZeroCadenceSinceMs = null,
            Erg = new(),
        };
        return riding with { Recorder = Recorder.Advance(riding.Recorder, riding.RideMs, Snapshot(riding)) };
    }

    private static RideState HandleSample(RideState state, TrainerSample sample, double nowMs)
    {
        if (!IsActive(state)) return state;

        var next = state with { Recorder = Recorder.Append(state.Recorder, sample) };

        if (sample.Power is { } power)
        {
            next = next with { RecentPower = RideMetrics.PushPower(next.RecentPower, new(next.RideMs, power)) };
            if (next.Status == RideStatus.Riding && CurrentTarget(next) is { Segment.ErgEnabled: true } target)
            {
                next = next with
                {
                    SegmentStats = RideMetrics.AddSegmentSample(next.SegmentStats, target.Segment.Index, power, target.Watts),
                };
            }
        }

        if (sample.Cadence is > 0)
        {
            next = next with { ZeroCadenceSinceMs = null };
            if (next is { Status: RideStatus.Paused, PauseReason: PauseReason.AutoPause, Options.AutoResume: true })
            {
                next = Resume(next);
            }
        }
        else if (sample.Cadence is not null)
        {
            next = next with { ZeroCadenceSinceMs = next.ZeroCadenceSinceMs ?? nowMs };
        }

        return next;
    }

    // Only reported cadence can trigger an auto-pause; with no cadence source the
    // timer never starts.
    private static RideState CheckAutoPause(RideState state, double nowMs) =>
        state.Status == RideStatus.Riding
        && state.Options.AutoPause
        && nowMs - state.ZeroCadenceSinceMs >= state.Options.AutoPauseAfterMs
            ? Pause(state, PauseReason.AutoPause)
            : state;

    private static RideState JumpTo(RideState state, double toElapsedMs, LapReason reason)
    {
        var next = state with
        {
            ElapsedMs = toElapsedMs,
            Laps = state.Laps.Add(new(reason, state.RideMs, state.ElapsedMs, toElapsedMs)),
            Erg = state.Erg with { LastSentAtMs = null },
        };
        var durationMs = Timeline.DurationMs(next.Timeline);
        return toElapsedMs >= durationMs ? Finish(next with { ElapsedMs = durationMs }) : next;
    }

    private static RideState HandleCommand(RideState state, RideCommand command, double nowMs)
    {
        if (command == RideCommand.Discard)
        {
            var released = IsActive(state) ? ReleaseTrainer(state) : state;
            return released with { Status = RideStatus.Aborted, PauseReason = null };
        }

        if (command == RideCommand.Start)
        {
            if (state.Status != RideStatus.Ready) return state;
            var started = state with { Status = RideStatus.Riding, LastTickMs = nowMs, Erg = new() };
            return started with { Recorder = Recorder.Advance(started.Recorder, 0, Snapshot(started)) };
        }

        if (!IsActive(state)) return state;

        switch (command)
        {
            case RideCommand.Pause:
                // Pausing an already trainer- or auto-paused ride makes it a manual
                // pause, so a reconnect or a pedal stroke no longer resumes it.
                return state.Status == RideStatus.Riding
                    ? Pause(state, PauseReason.Manual)
                    : state with { PauseReason = PauseReason.Manual };
            case RideCommand.Resume:
                return state.Status == RideStatus.Paused ? Resume(state) : state;
            case RideCommand.Stop:
                return Finish(state);
            case RideCommand.Skip:
                return JumpTo(state, CurrentSegment(state).EndSeconds * 1000, LapReason.Skip);
            case RideCommand.Back:
                var segment = CurrentSegment(state);
                var intoSegmentMs = state.ElapsedMs - segment.StartSeconds * 1000;
                var toSegment = intoSegmentMs < state.Options.BackThresholdMs && segment.Index > 0
                    ? state.Timeline[segment.Index - 1]
                    : segment;
                return JumpTo(state, toSegment.StartSeconds * 1000, LapReason.Back);
            case RideCommand.Extend:
                return Extend(state);
            default:
                throw new ArgumentOutOfRangeException(nameof(command), command, "Unknown ride command.");
        }
    }

    // An active ride always sits inside the timeline: reaching its end finishes it.
    private static RideSegment CurrentSegment(RideState state) =>
        state.Timeline[Timeline.FindSegmentIndex(state.Timeline, state.ElapsedMs)];

    // Known approximation, as in the original: after back-then-extend within one
    // segment, samples from the earlier pass beyond the split point stay with the
    // head piece in per-segment stats and row segment indexes.
    private static RideState Extend(RideState state)
    {
        var timeline = Timeline.Extend(state.Timeline, state.ElapsedMs, state.Options.ExtendMs);
        var inserted = timeline.Count - state.Timeline.Count;
        if (inserted == 0) return state;

        var segment = CurrentSegment(state);
        var firstMoved = state.ElapsedMs / 1000 > segment.StartSeconds ? segment.Index + 1 : segment.Index;
        int Remap(int index) => index < firstMoved ? index : index + inserted;
        double Shift(double ms) => ms > state.ElapsedMs ? ms + state.Options.ExtendMs : ms;
        return state with
        {
            Timeline = timeline,
            SegmentStats = RideMetrics.RemapSegmentStats(state.SegmentStats, Remap),
            Recorder = Recorder.RemapSegmentIndexes(state.Recorder, Remap),
            Laps = state.Laps.ConvertAll(lap => lap with
            {
                FromElapsedMs = Shift(lap.FromElapsedMs),
                ToElapsedMs = Shift(lap.ToElapsedMs),
            }),
        };
    }

    private static RideState HandleBias(RideState state, double percent)
    {
        if (state.Status == RideStatus.Finished || !double.IsFinite(percent)) return state;
        var options = state.Options;
        return state with
        {
            FtpBiasPercent = (int)Math.Min(options.MaxBiasPercent, Math.Max(options.MinBiasPercent, JsMath.Round(percent))),
        };
    }

    // While riding, ApplyErgPolicy moves the trainer to the new mode.
    private static RideState HandleErgMode(RideState state, bool enabled)
    {
        if (state.Status == RideStatus.Finished || state.ErgEnabled == enabled) return state;
        var next = state with { ErgEnabled = enabled, Erg = new() };
        if (next.Status == RideStatus.Riding) return next;
        return next.Status == RideStatus.Paused && enabled ? ReleaseTrainer(next) : SetTrainerErgMode(next, enabled);
    }

    private static RideState HandleTrainerStatus(RideState state, TrainerStatus status)
    {
        var next = state with { TrainerStatus = status };
        var connected = status == TrainerStatus.Connected;
        return state.Status switch
        {
            RideStatus.Idle => connected ? next with { Status = RideStatus.Ready } : next,
            RideStatus.Ready => connected ? next : next with { Status = RideStatus.Idle },
            RideStatus.Riding => connected ? next : Pause(next, PauseReason.Trainer),
            // A reconnected trainer has forgotten its target: resume a ride the
            // trainer paused, or re-send the pause target to one the rider paused.
            RideStatus.Paused when connected => state.PauseReason == PauseReason.Trainer ? Resume(next) : ReleaseTrainer(next),
            _ => next,
        };
    }

    // While riding, the trainer is in ERG only when the rider wants ERG and the
    // current segment is not free ride; then targets follow the write policy.
    private static RideState ApplyErgPolicy(RideState state, double nowMs)
    {
        var next = state;
        if (next.Status == RideStatus.Riding)
        {
            next = SetTrainerErgMode(next, next.ErgEnabled && (CurrentTarget(next)?.Segment.ErgEnabled ?? true));
        }
        if (ErgPolicy.TargetToSend(next, nowMs) is not { } target) return next;
        return next with
        {
            TrainerCommands = next.TrainerCommands.Add(new SetTargetPowerCommand(target.Watts)),
            Erg = new(target.Watts, nowMs) { LastSentSegmentIndex = target.Segment.Index },
        };
    }
}
