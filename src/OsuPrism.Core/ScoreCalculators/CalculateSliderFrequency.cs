
#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Game.Rulesets.Osu.Features;

namespace OsuFinder.App
{
    public class SliderFrequencyOptions
    {
        public double WindowMs { get; set; } = 4000.0;
        public double StepMs { get; set; } = 4000.0;
    }

    public class LocalSliderFrequencyResult
    {
        public double WindowStart { get; set; }
        public double WindowEnd { get; set; }
        public double WindowCentre { get; set; }

        public int SliderCount { get; set; }
        public int CircleCount { get; set; }
        public int TotalGameplayObjects { get; set; }

        public double Frequency { get; set; }
    }

    public class SliderFrequencyResult
    {
        public double GlobalFrequency { get; set; }

        public int SliderCount { get; set; }
        public int CircleCount { get; set; }
        public int TotalGameplayObjects { get; set; }

        public List<LocalSliderFrequencyResult> Windows { get; set; } = new();
    }

    public static class SliderFrequency
    {
        public static SliderFrequencyResult Calculate(
            OsuFeatureAccess map,
            SliderFrequencyOptions? options = null)
        {
            if (map == null)
                throw new ArgumentNullException(nameof(map));

            options ??= new SliderFrequencyOptions();

            ValidateOptions(options);

            int sliderCount = map.Sliders.Count;
            int circleCount = map.Circles.Count;
            int totalCount = sliderCount + circleCount;

            double globalFrequency = CalculateFrequency(sliderCount, totalCount);

            var result = new SliderFrequencyResult
            {
                GlobalFrequency = globalFrequency,
                SliderCount = sliderCount,
                CircleCount = circleCount,
                TotalGameplayObjects = totalCount
            };

            if (map.Gameplay.Count == 0)
                return result;

            double mapStart = map.Gameplay.Min(o => o.StartTime);
            double mapEnd = map.Gameplay.Max(o => o.StartTime);

            double windowStart = mapStart;

            while (windowStart <= mapEnd)
            {
                double windowEnd = Math.Min(
                    mapEnd,
                    windowStart + options.WindowMs);

                var objects = map.Gameplay
                    .Where(o =>
                        o.StartTime >= windowStart &&
                        (o.StartTime < windowEnd ||
                         (windowEnd == mapEnd && o.StartTime <= windowEnd)))
                    .ToList();

                int localSliderCount = objects.Count(o => o.IsSlider);
                int localCircleCount = objects.Count(o => o.IsCircle);
                int localTotalCount = localSliderCount + localCircleCount;

                result.Windows.Add(new LocalSliderFrequencyResult
                {
                    WindowStart = windowStart,
                    WindowEnd = windowEnd,
                    WindowCentre = (windowStart + windowEnd) / 2.0,

                    SliderCount = localSliderCount,
                    CircleCount = localCircleCount,
                    TotalGameplayObjects = localTotalCount,

                    Frequency = CalculateFrequency(
                        localSliderCount,
                        localTotalCount)
                });

                if (windowEnd >= mapEnd)
                    break;

                windowStart += options.StepMs;
            }

            return result;
        }

        public static double Global(
            OsuFeatureAccess map)
        {
            if (map == null)
                throw new ArgumentNullException(nameof(map));

            int sliderCount = map.Sliders.Count;
            int totalCount = sliderCount + map.Circles.Count;

            return CalculateFrequency(sliderCount, totalCount);
        }

        private static double CalculateFrequency(
            int sliderCount,
            int totalCount)
        {
            if (totalCount == 0)
                return 0;

            return sliderCount / (double)totalCount * 100.0;
        }

        private static void ValidateOptions(SliderFrequencyOptions options)
        {
            if (!double.IsFinite(options.WindowMs) || options.WindowMs <= 0)
                throw new ArgumentOutOfRangeException(
                    nameof(options.WindowMs),
                    "WindowMs must be greater than zero.");

            if (!double.IsFinite(options.StepMs) || options.StepMs <= 0)
                throw new ArgumentOutOfRangeException(
                    nameof(options.StepMs),
                    "StepMs must be greater than zero.");
        }
    }   
}
