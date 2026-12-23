// =====================================================================================================================
// OsuFeatureAccess.cs
//
// One-stop access layer over the osu!standard ruleset code (Osu Rulesets/*).
// Place this file inside the osu.Game.Rulesets.Osu project (same assembly), because it uses
// `internal` members such as OsuHitObject.BASE_SCORING_DISTANCE.
//
// Conventions
//   * Plain value that the game stores or computes once  -> read-only PROPERTY, filled in the constructor
//                                                           by calling the game's own property/function.
//   * Value that depends on TWO objects / a parameter    -> METHOD, call it whenever you need it
//                                                           (e.g. a.HeadDistanceTo(b)).
//   * Distances are available RAW (osu!pixels) and NORMALISED (circle diameters, CS-independent).
//   * Values that only exist for some object kinds are nullable (sliders -> Slider, first object -> no Diff data).
//
// Source files each section mirrors:
//   OsuConstants          -> OsuHitObject.cs, OsuDifficultyHitObject.cs, OsuHitWindows.cs, OsuBeatmapProcessor.cs, OsuPlayfield.cs
//   OsuBeatmapFeatures    -> OsuBeatmap.cs, IBeatmap difficulty/control points, OsuHitWindows.cs
//   HitObjectFeatures     -> OsuHitObject.cs, HitCircle.cs, OsuDifficultyHitObject.cs
//   SliderFeatures        -> Slider.cs (+ SliderPath)
//   NestedObjectFeatures  -> SliderHeadCircle.cs, SliderTick.cs, SliderRepeat.cs, SliderTailCircle.cs, SliderEndCircle.cs
//
// Ignored on purpose (per project restrictions): audio, hit samples, colours, spinner internals, slider curve type
// as a category (control point types are still exposed as raw strings in SliderFeatures.ControlPointTypes).
// The Evaluators/Skills/PerformanceCalculator files are difficulty/PP maths and are intentionally not wrapped.
// =====================================================================================================================

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Game.Beatmaps;
using osu.Game.Beatmaps.ControlPoints;
using osu.Game.Rulesets.Difficulty.Preprocessing;
using osu.Game.Rulesets.Objects;
using osu.Game.Rulesets.Objects.Legacy;
using osu.Game.Rulesets.Objects.Types;
using osu.Game.Rulesets.Osu.Beatmaps;
using osu.Game.Rulesets.Osu.Difficulty.Preprocessing;
using osu.Game.Rulesets.Osu.Objects;
using osu.Game.Rulesets.Osu.Scoring;
using osu.Game.Rulesets.Osu.UI;
using osu.Game.Rulesets.Scoring;
using osuTK;

namespace osu.Game.Rulesets.Osu.Features
{
    // -----------------------------------------------------------------------------------------------------------------
    // 1. CONSTANTS
    // -----------------------------------------------------------------------------------------------------------------

    /// <summary>Every constant defined by the ruleset that is relevant to gameplay geometry/timing.</summary>
    public static class OsuConstants
    {
        // OsuHitObject.cs
        public const float ObjectRadius = OsuHitObject.OBJECT_RADIUS;                      // 64
        public static readonly Vector2 ObjectDimensions = OsuHitObject.OBJECT_DIMENSIONS;  // (128,128)
        public const float BaseScoringDistance = 100f;                                     // OsuHitObject.BASE_SCORING_DISTANCE (internal in game code)
        public const double PreemptMin = OsuHitObject.PREEMPT_MIN;                         // 450  (AR10)
        public const double PreemptMid = OsuHitObject.PREEMPT_MID;                         // 1200 (AR5)
        public const double PreemptMax = OsuHitObject.PREEMPT_MAX;                         // 1800 (AR0)
        public static readonly DifficultyRange PreemptRange = OsuHitObject.PREEMPT_RANGE;

        // OsuDifficultyHitObject.cs
        public const int NormalisedRadius = OsuDifficultyHitObject.NORMALISED_RADIUS;      // 50
        public const int NormalisedDiameter = OsuDifficultyHitObject.NORMALISED_DIAMETER;  // 100
        public const int MinDeltaTime = OsuDifficultyHitObject.MIN_DELTA_TIME;             // 25 ms
        // private in the game code, re-derived here with identical formulas:
        public const float MaximumSliderRadius = NormalisedRadius * 2.4f;
        public const float AssumedSliderRadius = NormalisedRadius * 1.8f;

        // OsuHitWindows.cs
        public static readonly DifficultyRange GreatWindowRange = OsuHitWindows.GREAT_WINDOW_RANGE;
        public static readonly DifficultyRange OkWindowRange = OsuHitWindows.OK_WINDOW_RANGE;
        public static readonly DifficultyRange MehWindowRange = OsuHitWindows.MEH_WINDOW_RANGE;
        public const double MissWindow = OsuHitWindows.MISS_WINDOW;                        // 400

        // OsuBeatmapProcessor.cs
        public const int StackDistance = OsuBeatmapProcessor.STACK_DISTANCE;               // 3

        // OsuPlayfield.cs
        public static readonly Vector2 PlayfieldSize = OsuPlayfield.BASE_SIZE;             // (512,384)

        // Slider.cs / SliderEventGenerator (osu.Game)
        public const double SliderTailLeniency = SliderEventGenerator.TAIL_LENIENCY;

        // OsuHitObject.ApplyDefaultsToSelf: stacking offset per stack level is StackHeight * Scale * -6.4f
        public const float StackOffsetPerLevel = -6.4f;
    }

    // -----------------------------------------------------------------------------------------------------------------
    // 2. BEATMAP-LEVEL VARIABLES
    // -----------------------------------------------------------------------------------------------------------------

    public readonly record struct TimingPointInfo(double Time, double BeatLength, double Bpm, int TimeSignatureNumerator);

    public readonly record struct BreakInfo(double StartTime, double EndTime);

    public class OsuBeatmapFeatures
    {
        public IBeatmap Beatmap { get; }
        public double ClockRate { get; }

        // --- difficulty settings (BeatmapDifficulty) ---
        public double CircleSize { get; }
        public double ApproachRate { get; }
        public double OverallDifficulty { get; }
        public double DrainRate { get; }
        public double SliderMultiplier { get; }
        public double SliderTickRate { get; }
        public float StackLeniency { get; }

        // --- derived object sizing / timing (same formulas the game uses in OsuHitObject.ApplyDefaultsToSelf) ---
        public float Scale { get; }                       // CalculateScaleFromCircleSize(CS, true)
        public double Radius { get; }                     // OBJECT_RADIUS * Scale
        public double Diameter { get; }
        public double NormalisingFactor { get; }          // NORMALISED_RADIUS / Radius  (multiply raw distance to get "50 radius" units)
        public double TimePreempt { get; }                // IBeatmapDifficultyInfo.DifficultyRangeInt(AR, PREEMPT_RANGE)
        public double TimeFadeIn { get; }                 // 400 * min(1, preempt / PREEMPT_MIN)
        public double PreemptAdjustedForClockRate { get; }
        public double EffectiveApproachRate { get; }      // Effective AR after clock-rate adjustment (up to 11.0 on DT)

        // --- hit windows from OD (OsuHitWindows) ---
        public double HitWindowGreat { get; }
        public double HitWindowOk { get; }
        public double HitWindowMeh { get; }
        public double HitWindowMiss => OsuConstants.MissWindow;
        public double EffectiveOverallDifficulty { get; } // Effective OD after clock-rate adjustment (up to ~11.1 on DT)

        // --- counts (OsuBeatmap.GetStatistics) ---
        public int ObjectCount { get; }
        public int CircleCount { get; }
        public int SliderCount { get; }
        public int SpinnerCount { get; }

        // --- time span & rate-adjusted BPM ---
        public double FirstObjectTime { get; }
        public double LastObjectEndTime { get; }
        public double TotalLength { get; }                // LastObjectEndTime - FirstObjectTime (track ms)
        public double TotalBreakTime { get; }             // (track ms)
        public double EffectiveTotalLength { get; }       // TotalLength / ClockRate (real ms)
        public double EffectiveDrainLength { get; }       // max(0, TotalLength - TotalBreakTime) / ClockRate (real ms)
        public double BpmMain { get; }                    // Duration-weighted predominant BPM * ClockRate
        public double BpmMin { get; }                     // Minimum timing-point BPM * ClockRate
        public double BpmMax { get; }                     // Maximum timing-point BPM * ClockRate
        public IReadOnlyList<BreakInfo> Breaks { get; }
        public IReadOnlyList<TimingPointInfo> TimingPoints { get; }

        public Vector2 PlayfieldSize => OsuConstants.PlayfieldSize;

        public OsuBeatmapFeatures(IBeatmap beatmap, double clockRate = 1.0)
        {
            Beatmap = beatmap;
            ClockRate = clockRate > 0 ? clockRate : 1.0;

            var d = beatmap.Difficulty;
            CircleSize = d.CircleSize;
            ApproachRate = d.ApproachRate;
            OverallDifficulty = d.OverallDifficulty;
            DrainRate = d.DrainRate;
            SliderMultiplier = d.SliderMultiplier;
            SliderTickRate = d.SliderTickRate;
            StackLeniency = beatmap.StackLeniency;

            Scale = LegacyRulesetExtensions.CalculateScaleFromCircleSize(d.CircleSize, true);
            Radius = OsuConstants.ObjectRadius * Scale;
            Diameter = Radius * 2;
            NormalisingFactor = OsuConstants.NormalisedRadius / Radius;
            TimePreempt = IBeatmapDifficultyInfo.DifficultyRangeInt(d.ApproachRate, OsuConstants.PreemptRange);
            TimeFadeIn = 400 * Math.Min(1, TimePreempt / OsuConstants.PreemptMin);
            PreemptAdjustedForClockRate = TimePreempt / ClockRate;
            EffectiveApproachRate = PreemptAdjustedForClockRate > OsuConstants.PreemptMid
                ? (OsuConstants.PreemptMax - PreemptAdjustedForClockRate) / 120.0
                : 5.0 + (OsuConstants.PreemptMid - PreemptAdjustedForClockRate) / 150.0;

            var windows = new OsuHitWindows();
            windows.SetDifficulty(d.OverallDifficulty);
            HitWindowGreat = windows.WindowFor(HitResult.Great);
            HitWindowOk = windows.WindowFor(HitResult.Ok);
            HitWindowMeh = windows.WindowFor(HitResult.Meh);
            EffectiveOverallDifficulty = (79.5 - (HitWindowGreat / ClockRate)) / 6.0;

            var objs = beatmap.HitObjects;
            ObjectCount = objs.Count;
            CircleCount = objs.Count(h => h is HitCircle);
            SliderCount = objs.Count(h => h is Slider);
            SpinnerCount = objs.Count(h => h is Spinner);

            FirstObjectTime = objs.Count > 0 ? objs[0].StartTime : 0;
            LastObjectEndTime = objs.Count > 0 ? objs.Max(h => h.GetEndTime()) : 0;
            TotalLength = Math.Max(0, LastObjectEndTime - FirstObjectTime);

            Breaks = beatmap.Breaks.Select(b => new BreakInfo(b.StartTime, b.EndTime)).ToList();
            TotalBreakTime = beatmap.TotalBreakTime;
            EffectiveTotalLength = TotalLength / ClockRate;
            EffectiveDrainLength = Math.Max(0, TotalLength - TotalBreakTime) / ClockRate;

            TimingPoints = beatmap.ControlPointInfo.TimingPoints
                                  .Select(t => new TimingPointInfo(t.Time, t.BeatLength, t.BPM, t.TimeSignature.Numerator))
                                  .ToList();

            (BpmMain, BpmMin, BpmMax) = computeEffectiveBpmStats(TimingPoints, FirstObjectTime, LastObjectEndTime, ClockRate);
        }

        private static (double Main, double Min, double Max) computeEffectiveBpmStats(
            IReadOnlyList<TimingPointInfo> timingPoints,
            double firstObjTime,
            double lastObjEndTime,
            double clockRate)
        {
            if (timingPoints.Count == 0)
                return (0.0, 0.0, 0.0);

            var durationsByRoundedBpm = new Dictionary<int, (double Duration, double ExactBpmSum)>();
            double minBpm = double.PositiveInfinity;
            double maxBpm = 0.0;

            for (int i = 0; i < timingPoints.Count; i++)
            {
                double bpm = timingPoints[i].Bpm;
                if (!double.IsFinite(bpm) || bpm <= 0.0 || bpm > 10000.0)
                    continue;

                double segStart = i == 0 ? Math.Min(firstObjTime, timingPoints[i].Time) : timingPoints[i].Time;
                double segEnd = i + 1 < timingPoints.Count ? timingPoints[i + 1].Time : Math.Max(lastObjEndTime, segStart);
                double clampedStart = Math.Max(segStart, firstObjTime);
                double clampedEnd = Math.Min(segEnd, lastObjEndTime);
                double dur = Math.Max(0.0, clampedEnd - clampedStart);

                if (dur > 0.0 || timingPoints.Count == 1)
                {
                    if (bpm < minBpm) minBpm = bpm;
                    if (bpm > maxBpm) maxBpm = bpm;
                }

                // Round to 0.1 BPM buckets so tiny floating-point timing drift groups together.
                int bucket = (int)Math.Round(bpm * 10.0);
                double weight = dur > 0.0 ? dur : 1.0;
                if (durationsByRoundedBpm.TryGetValue(bucket, out var existing))
                    durationsByRoundedBpm[bucket] = (existing.Duration + weight, existing.ExactBpmSum + bpm * weight);
                else
                    durationsByRoundedBpm[bucket] = (weight, bpm * weight);
            }

            if (durationsByRoundedBpm.Count == 0)
                return (0.0, 0.0, 0.0);

            var best = durationsByRoundedBpm.Values.OrderByDescending(v => v.Duration).First();
            double mainBpm = (best.ExactBpmSum / best.Duration) * clockRate;
            if (!double.IsFinite(minBpm))
                minBpm = best.ExactBpmSum / best.Duration;
            if (maxBpm <= 0.0)
                maxBpm = minBpm;

            return (mainBpm, minBpm * clockRate, maxBpm * clockRate);
        }

        // --- functions (time dependent) ---

        public TimingControlPoint TimingPointAt(double time) => Beatmap.ControlPointInfo.TimingPointAt(time);

        public double BeatLengthAt(double time) => TimingPointAt(time).BeatLength;

        public double BpmAt(double time) => TimingPointAt(time).BPM;

        /// <summary>Position inside the current beat in [0,1). 0 = exactly on a beat, 0.5 = half a beat after, etc.</summary>
        public double BeatFractionAt(double time)
        {
            var tp = TimingPointAt(time);
            double frac = ((time - tp.Time) / tp.BeatLength) % 1.0;
            return frac < 0 ? frac + 1 : frac;
        }

        /// <summary>Same test as OsuHitObjectGenerationUtils.IsHitObjectOnBeat (1 ms tolerance).</summary>
        public bool IsOnBeat(double time, bool downbeatsOnly = false)
        {
            var tp = TimingPointAt(time);
            double beatLength = tp.BeatLength;
            if (downbeatsOnly) beatLength *= tp.TimeSignature.Numerator;
            return Math.Abs(time - tp.Time + 1) % beatLength < 2;
        }

        public bool IsInBreak(double time) => Breaks.Any(b => time >= b.StartTime && time <= b.EndTime);
    }

    // -----------------------------------------------------------------------------------------------------------------
    // 3. NESTED SLIDER OBJECTS (head, ticks, repeats, tail)
    // -----------------------------------------------------------------------------------------------------------------

    public enum NestedKind { Head, Tick, Repeat, Tail }

    public class NestedObjectFeatures
    {
        public OsuHitObject Source { get; }
        public NestedKind Kind { get; }
        public double StartTime { get; }
        public Vector2 Position { get; }
        public Vector2 StackedPosition { get; }
        public double TimePreempt { get; }
        public double TimeFadeIn { get; }

        /// <summary>SliderTick / SliderRepeat only: progress along the span path (0..1). Null otherwise.</summary>
        public double? PathProgress { get; }

        /// <summary>SliderTick only.</summary>
        public int? SpanIndex { get; }
        public double? SpanStartTime { get; }

        /// <summary>SliderRepeat / SliderTailCircle only (SliderEndCircle.RepeatIndex).</summary>
        public int? RepeatIndex { get; }

        public NestedObjectFeatures(OsuHitObject nested)
        {
            Source = nested;
            StartTime = nested.StartTime;
            Position = nested.Position;
            StackedPosition = nested.StackedPosition;
            TimePreempt = nested.TimePreempt;
            TimeFadeIn = nested.TimeFadeIn;

            switch (nested)
            {
                case SliderHeadCircle:
                    Kind = NestedKind.Head;
                    break;

                case SliderTick tick:
                    Kind = NestedKind.Tick;
                    PathProgress = tick.PathProgress;
                    SpanIndex = tick.SpanIndex;
                    SpanStartTime = tick.SpanStartTime;
                    break;

                case SliderRepeat repeat:
                    Kind = NestedKind.Repeat;
                    PathProgress = repeat.PathProgress;
                    RepeatIndex = repeat.RepeatIndex;
                    break;

                case SliderTailCircle tail:
                    Kind = NestedKind.Tail;
                    RepeatIndex = tail.RepeatIndex;
                    break;

                default:
                    throw new ArgumentException($"Unsupported nested type {nested.GetType().Name}", nameof(nested));
            }
        }
    }

    // -----------------------------------------------------------------------------------------------------------------
    // 4. SLIDER VARIABLES
    // -----------------------------------------------------------------------------------------------------------------

    public class SliderFeatures
    {
        public Slider Source { get; }

        // --- timing (Slider.cs) ---
        public double StartTime { get; }
        public double EndTime { get; }                   // StartTime + SpanCount * Distance / Velocity
        public double Duration { get; }
        public double SpanDuration { get; }
        public int SpanCount { get; }                    // RepeatCount + 1
        public int RepeatCount { get; }
        public double Velocity { get; }                  // path distance per ms
        public double VelocityPixelsPerSecond { get; }   // Velocity * 1000
        public double SliderVelocityMultiplier { get; }
        public double TickDistance { get; }
        public double TickDistanceMultiplier { get; }
        public bool GenerateTicks { get; }
        public bool ClassicSliderBehaviour { get; }

        // --- path geometry ---
        public double PathDistance { get; }              // Slider.Distance == Path.Distance  (length of ONE span, raw pixels)
        public double? ExpectedDistance { get; }         // Path.ExpectedDistance (the length written in the .osu file)
        public double TotalTravelDistance { get; }       // PathDistance * SpanCount
        public double PathDistanceNormalised { get; }    // in circle diameters
        public double TotalTravelDistanceNormalised { get; }
        public IReadOnlyList<Vector2> ControlPointPositions { get; }   // relative to slider Position
        public IReadOnlyList<string> ControlPointTypes { get; }        // raw; empty string for non-type points
        public int ControlPointCount { get; }

        // --- positions ---
        public Vector2 HeadPosition { get; }             // Slider.Position
        public Vector2 StackedHeadPosition { get; }
        public Vector2 EndPosition { get; }              // Position + CurvePositionAt(1)  (parity-aware: odd span count ends at path end)
        public Vector2 StackedEndPosition { get; }
        public Vector2 SingleSpanEndPosition { get; }    // Position + Path.PositionAt(1) regardless of repeats
        public double ChordLength { get; }               // |EndPosition - Position|  (raw)
        public double SingleSpanChordLength { get; }     // |SingleSpanEndPosition - Position| (raw)
        public bool EndsAtHead { get; }                  // true when SpanCount is even

        // --- nested objects ---
        public IReadOnlyList<NestedObjectFeatures> Nested { get; }
        public NestedObjectFeatures? Head { get; }
        public NestedObjectFeatures? Tail { get; }
        public IReadOnlyList<NestedObjectFeatures> Ticks { get; }
        public IReadOnlyList<NestedObjectFeatures> Repeats { get; }
        public int TickCount { get; }

        // --- lazy / difficulty-preprocessing travel (null if no difficulty object, e.g. first map object) ---
        public double? LazyTravelDistance { get; }
        public double? LazyTravelTime { get; }
        public Vector2? LazyEndPosition { get; }
        public double? TravelDistance { get; }           // lazy travel * max(1, RepeatCount^0.3)
        public double? TravelTime { get; }

        private readonly double radius;
        private readonly double normalisingFactor;

        public SliderFeatures(Slider slider, OsuDifficultyHitObject? diff)
        {
            Source = slider;
            radius = slider.Radius;
            normalisingFactor = OsuConstants.NormalisedRadius / radius;

            StartTime = slider.StartTime;
            EndTime = slider.EndTime;
            Duration = slider.Duration;
            SpanDuration = slider.SpanDuration;
            SpanCount = slider.SpanCount();
            RepeatCount = slider.RepeatCount;
            Velocity = slider.Velocity;
            VelocityPixelsPerSecond = slider.Velocity * 1000;
            SliderVelocityMultiplier = slider.SliderVelocityMultiplier;
            TickDistance = slider.TickDistance;
            TickDistanceMultiplier = slider.TickDistanceMultiplier;
            GenerateTicks = slider.GenerateTicks;
            ClassicSliderBehaviour = slider.ClassicSliderBehaviour;

            PathDistance = slider.Distance;
            ExpectedDistance = slider.Path.ExpectedDistance.Value;
            TotalTravelDistance = PathDistance * SpanCount;
            PathDistanceNormalised = PathDistance * normalisingFactor / OsuConstants.NormalisedDiameter;
            TotalTravelDistanceNormalised = TotalTravelDistance * normalisingFactor / OsuConstants.NormalisedDiameter;
            ControlPointPositions = slider.Path.ControlPoints.Select(c => c.Position).ToList();
            ControlPointTypes = slider.Path.ControlPoints.Select(c => c.Type?.ToString() ?? string.Empty).ToList();
            ControlPointCount = ControlPointPositions.Count;

            HeadPosition = slider.Position;
            StackedHeadPosition = slider.StackedPosition;
            EndPosition = slider.EndPosition;
            StackedEndPosition = slider.StackedEndPosition;
            SingleSpanEndPosition = slider.Position + slider.Path.PositionAt(1);
            ChordLength = (EndPosition - HeadPosition).Length;
            SingleSpanChordLength = (SingleSpanEndPosition - HeadPosition).Length;
            EndsAtHead = SpanCount % 2 == 0;

            Nested = slider.NestedHitObjects.OfType<OsuHitObject>().Select(n => new NestedObjectFeatures(n)).ToList();
            Head = Nested.FirstOrDefault(n => n.Kind == NestedKind.Head);
            Tail = Nested.FirstOrDefault(n => n.Kind == NestedKind.Tail);
            Ticks = Nested.Where(n => n.Kind == NestedKind.Tick).ToList();
            Repeats = Nested.Where(n => n.Kind == NestedKind.Repeat).ToList();
            TickCount = Ticks.Count;

            if (diff != null)
            {
                LazyTravelDistance = diff.LazyTravelDistance;
                LazyTravelTime = diff.LazyTravelTime;
                LazyEndPosition = diff.LazyEndPosition;
                TravelDistance = diff.TravelDistance;
                TravelTime = diff.TravelTime;
            }
        }

        // --- functions ---

        /// <summary>Position on a single span, progress 0..1, in absolute playfield coordinates (unstacked).</summary>
        public Vector2 PositionAt(double progress) => Source.Position + Source.Path.PositionAt(progress);

        public Vector2 StackedPositionAt(double progress) => Source.StackedPositionAt(progress);

        /// <summary>Position of the slider ball at an absolute time, accounting for repeats (reversal on odd spans).</summary>
        public Vector2 PositionAtTime(double time, bool stacked = false)
        {
            double elapsed = Math.Clamp((time - StartTime) / SpanDuration, 0, SpanCount);
            int span = Math.Min((int)Math.Floor(elapsed), SpanCount - 1);
            double frac = elapsed - span;
            if (span % 2 == 1) frac = 1 - frac;
            return (stacked ? Source.StackedPosition : Source.Position) + Source.Path.PositionAt(frac);
        }

        /// <summary>
        /// The slider's REAL path for one span, head to tail, as the game computed it (Path.CalculatedPath).
        /// Corners (e.g. the apex of a triangle-shaped slider) are exact vertices, so nothing is missed by sampling.
        /// Absolute playfield coordinates; <paramref name="stacked"/> applies the stack offset.
        /// </summary>
        public IReadOnlyList<Vector2> PathPolyline(bool stacked = true)
        {
            var origin = stacked ? Source.StackedPosition : Source.Position;
            var pts = new List<Vector2>();
            foreach (var v in Source.Path.CalculatedPath)
                pts.Add(origin + v);
            if (pts.Count == 0)
                pts.Add(origin);
            return pts;
        }

        /// <summary>Evenly spaced polyline for ONE span (count points, progress 0..1), absolute coordinates.</summary>
        public IReadOnlyList<Vector2> SampleSpan(int count, bool stacked = false)
        {
            var origin = stacked ? Source.StackedPosition : Source.Position;
            var pts = new List<Vector2>(count);
            for (int i = 0; i < count; i++)
                pts.Add(origin + Source.Path.PositionAt(count == 1 ? 0 : i / (double)(count - 1)));
            return pts;
        }

        /// <summary>Same as <see cref="SampleSpan"/> but relative to the slider head (translation-free shape).</summary>
        public IReadOnlyList<Vector2> SampleSpanRelative(int count)
        {
            var pts = new List<Vector2>(count);
            for (int i = 0; i < count; i++)
                pts.Add(Source.Path.PositionAt(count == 1 ? 0 : i / (double)(count - 1)));
            return pts;
        }

        /// <summary>Unit direction of travel along the single-span path at the given progress (numerical derivative).</summary>
        public Vector2 TangentAt(double progress, double epsilon = 0.005)
        {
            double p0 = Math.Clamp(progress - epsilon, 0, 1);
            double p1 = Math.Clamp(progress + epsilon, 0, 1);
            var v = Source.Path.PositionAt(p1) - Source.Path.PositionAt(p0);
            return v.LengthSquared > 1e-9f ? Vector2.Normalize(v) : Vector2.Zero;
        }

        /// <summary>Direction the cursor leaves the head in.</summary>
        public Vector2 HeadTangent() => TangentAt(0);

        /// <summary>Direction of travel at the moment the slider ends (parity-aware: reversed when the last span runs backwards).</summary>
        public Vector2 ExitTangent()
        {
            var t = TangentAt(1);
            return EndsAtHead ? -t : t;
        }

        /// <summary>Total absolute turning of the single-span path in radians (numerical, `samples` segments).</summary>
        public double TotalAbsoluteTurning(int samples = 32)
        {
            var pts = SampleSpanRelative(samples + 1);
            double total = 0;
            for (int i = 1; i < pts.Count - 1; i++)
            {
                var a = pts[i] - pts[i - 1];
                var b = pts[i + 1] - pts[i];
                if (a.LengthSquared < 1e-9f || b.LengthSquared < 1e-9f) continue;
                total += Math.Abs(Math.Atan2(a.X * b.Y - a.Y * b.X, Vector2.Dot(a, b)));
            }
            return total;
        }

        /// <summary>Path length / chord length of one span (1 = straight line). Returns null for closed loops (chord ≈ 0).</summary>
        public double? SinuosityRatio() => SingleSpanChordLength > 1e-6 ? PathDistance / SingleSpanChordLength : null;
    }

    // -----------------------------------------------------------------------------------------------------------------
    // 5. PER-OBJECT VARIABLES (+ pairwise functions)
    // -----------------------------------------------------------------------------------------------------------------

    public enum OsuObjectKind { Circle, Slider, Spinner }

    public class HitObjectFeatures
    {
        public OsuHitObject Source { get; }
        public OsuBeatmapFeatures BeatmapInfo { get; }
        public OsuDifficultyHitObject? Diff { get; }   // raw game object, null for the first object of the map

        // --- identity ---
        public int Index { get; }                      // index in beatmap.HitObjects (spinners included)
        public OsuObjectKind Kind { get; }
        public bool IsCircle => Kind == OsuObjectKind.Circle;
        public bool IsSlider => Kind == OsuObjectKind.Slider;
        public bool IsSpinner => Kind == OsuObjectKind.Spinner;
        public SliderFeatures? SliderData { get; }     // null unless IsSlider

        // --- time ---
        public double StartTime { get; }
        public double EndTime { get; }                 // GetEndTime(): StartTime for circles
        public double Duration { get; }
        public double TimePreempt { get; }
        public double TimeFadeIn { get; }
        public double AppearTime { get; }              // StartTime - TimePreempt

        // --- position / size ---
        public Vector2 Position { get; }
        public float X { get; }
        public float Y { get; }
        public Vector2 StackedPosition { get; }
        public Vector2 EndPosition { get; }
        public Vector2 StackedEndPosition { get; }
        public int StackHeight { get; }
        public Vector2 StackOffset { get; }
        public float Scale { get; }
        public double Radius { get; }
        public double Diameter { get; }
        public double NormalisingFactor { get; }       // NORMALISED_RADIUS / Radius
        public Vector2 PositionRelative { get; }       // Position / PlayfieldSize, in [0,1] when on screen
        public Vector2 StackedPositionRelative { get; }
        public double DistanceFromPlayfieldCentre { get; }

        // --- combo structure ---
        public bool NewCombo { get; }
        public int ComboOffset { get; }
        public int IndexInCurrentCombo { get; }
        public int ComboIndex { get; }
        public int ComboIndexWithOffsets { get; }
        public bool LastInCombo { get; }

        // --- timing context ---
        public double BeatLength { get; }
        public double Bpm { get; }
        public double BeatFraction { get; }            // [0,1) position within the beat
        public bool IsOnBeat { get; }
        public bool IsOnDownbeat { get; }

        // --- hit windows (circles & slider heads; null otherwise) ---
        public double? HitWindowGreat { get; }
        public double? HitWindowOk { get; }
        public double? HitWindowMeh { get; }

        // --- OsuDifficultyHitObject variables (all null when Diff == null) ---
        public double? DeltaTime { get; }                       // base DifficultyHitObject.DeltaTime (ms, clock-rate adjusted)
        public double? AdjustedDeltaTime { get; }               // max(DeltaTime, 25)
        public double? LastObjectEndDeltaTime { get; }          // previous end -> this start, min 25
        public double? Preempt { get; }                         // TimePreempt / ClockRate
        public double? JumpDistance { get; }                    // normalised, prev start -> this start
        public double? LazyJumpDistance { get; }                // normalised, prev lazy end -> this start
        public double? MinimumJumpDistance { get; }
        public double? MinimumJumpTime { get; }
        public double? TravelDistance { get; }                  // normalised, slider-only
        public double? TravelTime { get; }
        public Vector2? LazyEndPosition { get; }
        public double? LazyTravelDistance { get; }
        public double? LazyTravelTime { get; }
        public double? Angle { get; }                           // (prev2, prev, current) angle in radians, [0,pi]
        public double? NormalisedVectorAngle { get; }           // atan2(|dy|,|dx|) of prev->current
        public double? SmallCircleBonus { get; }
        public double? OverallDifficultyAtObject { get; }       // OsuDifficultyHitObject.OverallDifficulty
        public double? DifficultyHitWindowGreat { get; }        // base DifficultyHitObject.HitWindowGreat (clock-rate adjusted)

        // --- neighbours (set by OsuFeatureAccess after all wrappers exist) ---
        public HitObjectFeatures? Previous { get; internal set; }
        public HitObjectFeatures? Next { get; internal set; }

        public HitObjectFeatures(OsuHitObject obj, int index, OsuBeatmapFeatures beatmapInfo, OsuDifficultyHitObject? diff)
        {
            Source = obj;
            Index = index;
            BeatmapInfo = beatmapInfo;
            Diff = diff;

            Kind = obj switch
            {
                Slider => OsuObjectKind.Slider,
                Spinner => OsuObjectKind.Spinner,
                _ => OsuObjectKind.Circle
            };

            if (obj is Slider s)
                SliderData = new SliderFeatures(s, diff);

            StartTime = obj.StartTime;
            EndTime = obj.GetEndTime();
            Duration = EndTime - StartTime;
            TimePreempt = obj.TimePreempt;
            TimeFadeIn = obj.TimeFadeIn;
            AppearTime = StartTime - TimePreempt;

            Position = obj.Position;
            X = obj.X;
            Y = obj.Y;
            StackedPosition = obj.StackedPosition;
            EndPosition = obj.EndPosition;
            StackedEndPosition = obj.StackedEndPosition;
            StackHeight = obj.StackHeight;
            StackOffset = obj.StackOffset;
            Scale = obj.Scale;
            Radius = obj.Radius;
            Diameter = obj.Radius * 2;
            NormalisingFactor = OsuConstants.NormalisedRadius / obj.Radius;
            PositionRelative = new Vector2(Position.X / OsuConstants.PlayfieldSize.X, Position.Y / OsuConstants.PlayfieldSize.Y);
            StackedPositionRelative = new Vector2(StackedPosition.X / OsuConstants.PlayfieldSize.X, StackedPosition.Y / OsuConstants.PlayfieldSize.Y);
            DistanceFromPlayfieldCentre = (Position - OsuConstants.PlayfieldSize / 2).Length;

            NewCombo = obj.NewCombo;
            ComboOffset = obj.ComboOffset;
            IndexInCurrentCombo = obj.IndexInCurrentCombo;
            ComboIndex = obj.ComboIndex;
            ComboIndexWithOffsets = obj.ComboIndexWithOffsets;
            LastInCombo = obj.LastInCombo;

            BeatLength = beatmapInfo.BeatLengthAt(StartTime);
            Bpm = beatmapInfo.BpmAt(StartTime);
            BeatFraction = beatmapInfo.BeatFractionAt(StartTime);
            IsOnBeat = beatmapInfo.IsOnBeat(StartTime);
            IsOnDownbeat = beatmapInfo.IsOnBeat(StartTime, true);

            // Hit windows live on the circle (or on the slider head for sliders).
            var windowSource = obj is Slider sl ? sl.HeadCircle : obj;
            if (windowSource != null && obj is not Spinner)
            {
                HitWindowGreat = beatmapInfo.HitWindowGreat;
                HitWindowOk = beatmapInfo.HitWindowOk;
                HitWindowMeh = beatmapInfo.HitWindowMeh;
            }

            if (diff != null)
            {
                DeltaTime = diff.DeltaTime;
                AdjustedDeltaTime = diff.AdjustedDeltaTime;
                LastObjectEndDeltaTime = diff.LastObjectEndDeltaTime;
                Preempt = diff.Preempt;
                JumpDistance = diff.JumpDistance;
                LazyJumpDistance = diff.LazyJumpDistance;
                MinimumJumpDistance = diff.MinimumJumpDistance;
                MinimumJumpTime = diff.MinimumJumpTime;
                TravelDistance = diff.TravelDistance;
                TravelTime = diff.TravelTime;
                LazyEndPosition = diff.LazyEndPosition;
                LazyTravelDistance = diff.LazyTravelDistance;
                LazyTravelTime = diff.LazyTravelTime;
                Angle = diff.Angle;
                NormalisedVectorAngle = diff.NormalisedVectorAngle;
                SmallCircleBonus = diff.SmallCircleBonus;
                OverallDifficultyAtObject = diff.OverallDifficulty;
                DifficultyHitWindowGreat = diff.HitWindowGreat;
            }
        }

        // =============================================================================================================
        // FUNCTIONS: object <-> object  (call as a.Something(b))
        // "Head" = StackedPosition (where the object is clicked). "Exit" = StackedEndPosition (where it ends).
        // Distances ending in Norm are in circle diameters; everything else is raw osu!pixels.
        // =============================================================================================================

        // ---- time ----
        /// <summary>Start-to-start interval (ms). Positive if other is later.</summary>
        public double DeltaTimeTo(HitObjectFeatures other) => other.StartTime - StartTime;

        /// <summary>End-to-start gap (ms): time the cursor has to travel after this object finishes.</summary>
        public double GapTo(HitObjectFeatures other) => other.StartTime - EndTime;

        /// <summary>Interval ratio between (this->other) and (other->third); always >= 1. Rhythm change measure.</summary>
        public double IntervalRatio(HitObjectFeatures other, HitObjectFeatures third)
        {
            double a = Math.Max(1, DeltaTimeTo(other));
            double b = Math.Max(1, other.DeltaTimeTo(third));
            return Math.Max(a, b) / Math.Min(a, b);
        }

        // ---- distance ----
        public double HeadDistanceTo(HitObjectFeatures other, bool stacked = true)
            => ((stacked ? other.StackedPosition : other.Position) - (stacked ? StackedPosition : Position)).Length;

        public double HeadDistanceToNorm(HitObjectFeatures other, bool stacked = true)
            => HeadDistanceTo(other, stacked) / Diameter;

        /// <summary>Slider end (or circle itself) -> other's head. The true "movement" distance with the real slider end.</summary>
        public double ExitDistanceTo(HitObjectFeatures other, bool stacked = true)
            => ((stacked ? other.StackedPosition : other.Position) - (stacked ? StackedEndPosition : EndPosition)).Length;

        public double ExitDistanceToNorm(HitObjectFeatures other, bool stacked = true)
            => ExitDistanceTo(other, stacked) / Diameter;

        /// <summary>Lazy-end -> other's head, normalised by the game's rule (needs Diff data on other). Mirrors LazyJumpDistance.</summary>
        public double? LazyDistanceToNorm(HitObjectFeatures other) => other.LazyJumpDistance.HasValue ? other.LazyJumpDistance / OsuConstants.NormalisedDiameter : null;

        // ---- vectors / angles ----
        public Vector2 HeadVectorTo(HitObjectFeatures other, bool stacked = true)
            => (stacked ? other.StackedPosition : other.Position) - (stacked ? StackedPosition : Position);

        public Vector2 ExitVectorTo(HitObjectFeatures other, bool stacked = true)
            => (stacked ? other.StackedPosition : other.Position) - (stacked ? StackedEndPosition : EndPosition);

        /// <summary>Absolute direction (radians, -pi..pi) of the exit->head movement. Stacks give 0 (check IsStackedWith first).</summary>
        public double DirectionTo(HitObjectFeatures other)
        {
            var v = ExitVectorTo(other);
            return Math.Atan2(v.Y, v.X);
        }

        /// <summary>Direction folded to an axis (0..pi): 0 = horizontal, pi/2 = vertical. Mirror-invariant variants: use |sin|, |cos|.</summary>
        public double AxisTo(HitObjectFeatures other)
        {
            double d = DirectionTo(other) % Math.PI;
            return d < 0 ? d + Math.PI : d;
        }

        /// <summary>Movement speed in diameters per ms; time is clamped to <paramref name="minTime"/> to avoid blow-ups.</summary>
        public double SpeedTo(HitObjectFeatures other, double minTime = OsuConstants.MinDeltaTime)
            => ExitDistanceToNorm(other) / Math.Max(GapTo(other), minTime);

        // ---- spatial relations ----
        public bool IsStackedWith(HitObjectFeatures other)
            => HeadDistanceTo(other, stacked: false) < OsuConstants.StackDistance;

        /// <summary>Circles overlap visually (head distance below one diameter).</summary>
        public bool OverlapsWith(HitObjectFeatures other) => HeadDistanceTo(other) < Diameter;

        /// <summary>Distance (raw) from this object's position to the nearest playfield edge. Negative if outside.</summary>
        public double DistanceToNearestEdge()
        {
            var p = Position;
            var s = OsuConstants.PlayfieldSize;
            return Math.Min(Math.Min(p.X, s.X - p.X), Math.Min(p.Y, s.Y - p.Y));
        }

        // ---- game's own per-object functions ----
        /// <summary>OsuDifficultyHitObject.OpacityAt. Null when there is no Diff object.</summary>
        public double? OpacityAt(double time, bool hidden = false) => Diff?.OpacityAt(time, hidden);

        /// <summary>OsuDifficultyHitObject.CalculateDoubleTapFeasibility against the next object. Null when unavailable.</summary>
        public double? DoubleTapFeasibility() => Diff?.CalculateDoubleTapFeasibility(Next?.Diff);

        // =============================================================================================================
        // FUNCTIONS: three objects  (a.TurnAngle(b, c) -> angle at b)
        // =============================================================================================================

        /// <summary>Unsigned angle at <paramref name="middle"/> between (first -> middle) and (last -> middle), [0,pi]. Same formula as the game's calculateAngle.</summary>
        public static double AngleAt(HitObjectFeatures first, HitObjectFeatures middle, HitObjectFeatures last)
            => AngleAt(first.StackedEndPosition, middle.StackedPosition, last.StackedPosition);

        public static double AngleAt(Vector2 first, Vector2 middle, Vector2 last)
        {
            var v1 = first - middle;
            var v2 = last - middle;
            float dot = Vector2.Dot(v1, v2);
            float det = v1.X * v2.Y - v1.Y * v2.X;
            return Math.Abs(Math.Atan2(det, dot));
        }

        /// <summary>
        /// SIGNED turn (radians, -pi..pi) at <paramref name="middle"/>: 0 = straight on, ±pi = full reversal.
        /// Sign tells left/right so zigzag (alternating) and curving (same sign) flow can be told apart.
        /// </summary>
        public static double SignedTurn(HitObjectFeatures first, HitObjectFeatures middle, HitObjectFeatures last)
        {
            var a = middle.StackedPosition - first.StackedEndPosition;
            var b = last.StackedPosition - middle.StackedEndPosition;
            return Math.Atan2(a.X * b.Y - a.Y * b.X, Vector2.Dot(a, b));
        }
    }

    // -----------------------------------------------------------------------------------------------------------------
    // 6. ENTRY POINT
    // -----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Build once per beatmap, then read everything from it.
    ///
    ///   // `playable` must be a processed OsuBeatmap (defaults applied, stacking applied), e.g.
    ///   //   var playable = workingBeatmap.GetPlayableBeatmap(new OsuRuleset().RulesetInfo, Array.Empty&lt;Mod&gt;());
    ///   var map = OsuFeatureAccess.FromBeatmap(playable);
    ///
    ///   map.Beatmap.CircleSize;                         // beatmap-level variable
    ///   map.Objects[10].StartTime;                      // object variable
    ///   map.Objects[10].SliderData?.PathDistance;           // slider variable
    ///   map.Objects[10].ExitDistanceToNorm(map.Objects[11]);   // object-to-object function
    ///   HitObjectFeatures.SignedTurn(a, b, c);          // three-object function
    /// </summary>
    public class OsuFeatureAccess
    {
        public OsuBeatmapFeatures Beatmap { get; }

        /// <summary>Every object in map order, spinners included (so Index matches beatmap.HitObjects and game semantics stay intact).</summary>
        public IReadOnlyList<HitObjectFeatures> Objects { get; }

        /// <summary>Circles and sliders only (spinners dropped). Previous/Next still point into <see cref="Objects"/>.</summary>
        public IReadOnlyList<HitObjectFeatures> Gameplay { get; }

        public IReadOnlyList<HitObjectFeatures> Circles { get; }
        public IReadOnlyList<HitObjectFeatures> Sliders { get; }
        public IReadOnlyList<OsuDifficultyHitObject> DifficultyObjects { get; }

        private OsuFeatureAccess(
            OsuBeatmapFeatures beatmap,
            List<HitObjectFeatures> objects,
            List<OsuDifficultyHitObject> difficultyObjects)
        {
            Beatmap = beatmap;
            Objects = objects;
            DifficultyObjects = difficultyObjects;
            Gameplay = objects.Where(o => !o.IsSpinner).ToList();
            Circles = objects.Where(o => o.IsCircle).ToList();
            Sliders = objects.Where(o => o.IsSlider).ToList();
        }

        /// <param name="beatmap">A playable, processed osu!standard beatmap (OsuBeatmap).</param>
        /// <param name="clockRate">1.0 = no rate mods. Only affects the Diff-derived time values.</param>
        public static OsuFeatureAccess FromBeatmap(IBeatmap beatmap, double clockRate = 1.0)
        {
            var info = new OsuBeatmapFeatures(beatmap, clockRate);
            var hitObjects = beatmap.HitObjects.OfType<OsuHitObject>().ToList();

            // Same construction the game does in OsuDifficultyCalculator.CreateDifficultyHitObjects:
            // object i (i >= 1) gets a difficulty object built from (object i, object i-1).
            var diffList = new List<DifficultyHitObject>(hitObjects.Count);
            var typedDiffList = new List<OsuDifficultyHitObject>(Math.Max(0, hitObjects.Count - 1));
            var diffByIndex = new OsuDifficultyHitObject?[hitObjects.Count];

            for (int i = 1; i < hitObjects.Count; i++)
            {
                var d = new OsuDifficultyHitObject(hitObjects[i], hitObjects[i - 1], info.ClockRate, diffList, diffList.Count);
                diffList.Add(d);
                typedDiffList.Add(d);
                diffByIndex[i] = d;
            }

            var wrapped = new List<HitObjectFeatures>(hitObjects.Count);
            for (int i = 0; i < hitObjects.Count; i++)
                wrapped.Add(new HitObjectFeatures(hitObjects[i], i, info, diffByIndex[i]));

            for (int i = 0; i < wrapped.Count; i++)
            {
                wrapped[i].Previous = i > 0 ? wrapped[i - 1] : null;
                wrapped[i].Next = i < wrapped.Count - 1 ? wrapped[i + 1] : null;
            }

            return new OsuFeatureAccess(info, wrapped, typedDiffList);
        }

        // --- functions over the whole map ---

        /// <summary>Objects (spinners included) whose StartTime lies in [from, to].</summary>
        public IEnumerable<HitObjectFeatures> ObjectsBetween(double from, double to)
            => Objects.Where(o => o.StartTime >= from && o.StartTime <= to);

        /// <summary>Objects currently on screen at <paramref name="time"/> (appeared, not yet past their end).</summary>
        public IEnumerable<HitObjectFeatures> VisibleAt(double time)
            => Objects.Where(o => o.AppearTime <= time && o.EndTime >= time);

        /// <summary>The object whose [StartTime, EndTime] contains the time, or the closest preceding one.</summary>
        public HitObjectFeatures? ObjectAt(double time)
            => Objects.LastOrDefault(o => o.StartTime <= time);

        /// <summary>Consecutive window of gameplay objects around an index, clamped to the map.</summary>
        public IReadOnlyList<HitObjectFeatures> Window(int centreIndex, int before, int after)
        {
            int start = Math.Max(0, centreIndex - before);
            int end = Math.Min(Objects.Count - 1, centreIndex + after);
            return Objects.Skip(start).Take(end - start + 1).ToList();
        }

        /// <summary>All (a, b, c) consecutive gameplay triples: the basis for angle / turn / rhythm-ratio features.</summary>
        public IEnumerable<(HitObjectFeatures A, HitObjectFeatures B, HitObjectFeatures C)> Triples()
        {
            for (int i = 2; i < Gameplay.Count; i++)
                yield return (Gameplay[i - 2], Gameplay[i - 1], Gameplay[i]);
        }

        /// <summary>All consecutive gameplay pairs (a -> b).</summary>
        public IEnumerable<(HitObjectFeatures A, HitObjectFeatures B)> Pairs()
        {
            for (int i = 1; i < Gameplay.Count; i++)
                yield return (Gameplay[i - 1], Gameplay[i]);
        }
    }
}