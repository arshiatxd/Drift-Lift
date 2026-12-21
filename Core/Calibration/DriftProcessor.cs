using System;
using System.Diagnostics;
using DriftLift.Models;

namespace DriftLift.Core.Calibration
{
    public class DriftProcessor
    {
        // ##== Filter & Tracking State ==##
        private struct OneEuroAxis
        {
            public double LastFiltered;
            public double LastDeriv;
            public bool Initialized;

            public void Reset()
            {
                LastFiltered = 0;
                LastDeriv = 0;
                Initialized = false;
            }
        }

        private struct StickState
        {
            public OneEuroAxis EuroX;
            public OneEuroAxis EuroY;
            public bool InDeadzone;
            public double LastRawX;
            public double LastRawY;
            public bool HasLastRaw;
            public long LastSampleTicks;
            public int StationarySamples;
            public int UpdatesSinceRecompute;
            public double PeakDirX;
            public double PeakDirY;
            public double PeakMag;
            public long PeakTicks;
            public long DeadzoneEnteredTicks;
            public bool SuppressingSnapback;

            public void ResetDynamicState()
            {
                EuroX.Reset();
                EuroY.Reset();
                InDeadzone = true;
                StationarySamples = 0;
                PeakMag = 0;
                PeakTicks = 0;
                DeadzoneEnteredTicks = 0;
                SuppressingSnapback = false;
            }
        }

        // ##== Fields & Zero-Allocation Ring Buffers ==##
        private const double MadToSigma = 1.4826;
        private const double DefaultDt = 0.001;
        private const double MinDt = 0.0005;
        private const double MaxDt = 0.05;
        private const double DerivativeCutoffHz = 1.0;
        private const double FlickBypassThreshold = 0.25;
        private const double SnapbackPeakThreshold = 0.65;
        private const double SnapbackCeiling = 0.28;
        private const double SnapbackWindowMs = 65.0;
        private const double SnapbackSettleMs = 15.0;

        private static readonly long SnapbackWindowTicks = (long)(Stopwatch.Frequency * (SnapbackWindowMs / 1000.0));
        private static readonly long SnapbackSettleTicks = (long)(Stopwatch.Frequency * (SnapbackSettleMs / 1000.0));

        private readonly int _windowSize;
        private readonly (double x, double y)[] _leftRing;
        private readonly (double x, double y)[] _rightRing;
        private readonly double[] _scratchX;
        private readonly double[] _scratchY;
        private readonly double[] _scratchDist;
        private int _leftHead;
        private int _rightHead;
        private int _leftCount;
        private int _rightCount;
        private double _leftSumX, _leftSumY;
        private double _rightSumX, _rightSumY;
        private double _leftSumSqX, _leftSumSqY;
        private double _rightSumSqX, _rightSumSqY;
        private readonly object _leftLock = new();
        private readonly object _rightLock = new();

        private readonly double[] _leftMaxRadiusBuckets = new double[360];
        private readonly double[] _rightMaxRadiusBuckets = new double[360];
        private int _leftBucketCount;
        private int _rightBucketCount;
        private double _leftBucketSumErr;
        private double _rightBucketSumErr;

        private StickState _leftState;
        private StickState _rightState;

        public CalibrationProfile Profile { get; set; } = new CalibrationProfile();
        public StickDriftMetrics LeftMetrics { get; } = new StickDriftMetrics();
        public StickDriftMetrics RightMetrics { get; } = new StickDriftMetrics();

        public double SimulatedLeftOffsetX { get; set; }
        public double SimulatedLeftOffsetY { get; set; }
        public double SimulatedRightOffsetX { get; set; }
        public double SimulatedRightOffsetY { get; set; }

        public DriftProcessor(int historyWindowSamples = 120)
        {
            _windowSize = Math.Max(16, historyWindowSamples);
            _leftRing = new (double x, double y)[_windowSize];
            _rightRing = new (double x, double y)[_windowSize];
            _scratchX = new double[_windowSize + 1];
            _scratchY = new double[_windowSize + 1];
            _scratchDist = new double[_windowSize + 1];
            _leftState.InDeadzone = true;
            _rightState.InDeadzone = true;
            ResetMetrics();
        }

        public void ResetMetrics()
        {
            Array.Clear(_leftMaxRadiusBuckets, 0, 360);
            Array.Clear(_rightMaxRadiusBuckets, 0, 360);
            _leftBucketCount = 0;
            _rightBucketCount = 0;
            _leftBucketSumErr = 0;
            _rightBucketSumErr = 0;

            LeftMetrics.LiveCircularityError = 0;
            LeftMetrics.AverageCircularityError = 0;
            LeftMetrics.MinCircularityError = 999;
            LeftMetrics.MaxCircularityError = 0;
            LeftMetrics.ObservedMaxRadius = 0;
            LeftMetrics.SnapbackSuppressCount = 0;
            RightMetrics.LiveCircularityError = 0;
            RightMetrics.AverageCircularityError = 0;
            RightMetrics.MinCircularityError = 999;
            RightMetrics.MaxCircularityError = 0;
            RightMetrics.ObservedMaxRadius = 0;
            RightMetrics.SnapbackSuppressCount = 0;
        }

        public void ResetCalibrationState()
        {
            lock (_leftLock)
            {
                Array.Clear(_leftRing, 0, _leftRing.Length);
                _leftHead = 0;
                _leftCount = 0;
                _leftSumX = 0;
                _leftSumY = 0;
                _leftSumSqX = 0;
                _leftSumSqY = 0;
            }
            lock (_rightLock)
            {
                Array.Clear(_rightRing, 0, _rightRing.Length);
                _rightHead = 0;
                _rightCount = 0;
                _rightSumX = 0;
                _rightSumY = 0;
                _rightSumSqX = 0;
                _rightSumSqY = 0;
            }
            _leftState.ResetDynamicState();
            _leftState.HasLastRaw = false;
            _leftState.LastSampleTicks = 0;
            _leftState.UpdatesSinceRecompute = 0;
            _rightState.ResetDynamicState();
            _rightState.HasLastRaw = false;
            _rightState.LastSampleTicks = 0;
            _rightState.UpdatesSinceRecompute = 0;

            LeftMetrics.CenterOffsetX = 0;
            LeftMetrics.CenterOffsetY = 0;
            LeftMetrics.RestingNoiseVariance = 0;
            LeftMetrics.RobustSigma = 0;
            LeftMetrics.DriftCorrectionSamples = 0;
            LeftMetrics.IsInDeadzone = true;

            RightMetrics.CenterOffsetX = 0;
            RightMetrics.CenterOffsetY = 0;
            RightMetrics.RestingNoiseVariance = 0;
            RightMetrics.RobustSigma = 0;
            RightMetrics.DriftCorrectionSamples = 0;
            RightMetrics.IsInDeadzone = true;

            ResetMetrics();
        }

        public (double lx, double ly, double lDeadzone, double rx, double ry, double rDeadzone) AutoFixStickDrift(double currentLx = 0, double currentLy = 0, double currentRx = 0, double currentRy = 0)
        {
            return AutoCalibrateBoth(currentLx, currentLy, currentRx, currentRy);
        }

        // ##== Robust Median + MAD Auto Calibration ==##
        public (double lx, double ly, double lDeadzone, double rx, double ry, double rDeadzone) AutoCalibrateBoth(double currentLx, double currentLy, double currentRx, double currentRy)
        {
            AnalyzeRingRobust(_leftRing, _leftCount, _leftLock,
                currentLx + SimulatedLeftOffsetX, currentLy + SimulatedLeftOffsetY,
                Profile.LeftStick.MaxDriftThreshold,
                out double leftX, out double leftY, out double lDz, out double lHyst, out double leftSigma);

            AnalyzeRingRobust(_rightRing, _rightCount, _rightLock,
                currentRx + SimulatedRightOffsetX, currentRy + SimulatedRightOffsetY,
                Profile.RightStick.MaxDriftThreshold,
                out double rightX, out double rightY, out double rDz, out double rHyst, out double rightSigma);

            Profile.LeftStick.CenterOffsetX = Math.Round(leftX, 4);
            Profile.LeftStick.CenterOffsetY = Math.Round(leftY, 4);
            Profile.LeftStick.DeadzoneRadius = lDz;
            Profile.LeftStick.DeadzoneHysteresis = lHyst;

            Profile.RightStick.CenterOffsetX = Math.Round(rightX, 4);
            Profile.RightStick.CenterOffsetY = Math.Round(rightY, 4);
            Profile.RightStick.DeadzoneRadius = rDz;
            Profile.RightStick.DeadzoneHysteresis = rHyst;

            LeftMetrics.CenterOffsetX = Profile.LeftStick.CenterOffsetX;
            LeftMetrics.CenterOffsetY = Profile.LeftStick.CenterOffsetY;
            LeftMetrics.RobustSigma = leftSigma;
            LeftMetrics.RestingNoiseVariance = leftSigma * leftSigma;
            LeftMetrics.IsInDeadzone = true;

            RightMetrics.CenterOffsetX = Profile.RightStick.CenterOffsetX;
            RightMetrics.CenterOffsetY = Profile.RightStick.CenterOffsetY;
            RightMetrics.RobustSigma = rightSigma;
            RightMetrics.RestingNoiseVariance = rightSigma * rightSigma;
            RightMetrics.IsInDeadzone = true;

            _leftState.ResetDynamicState();
            _rightState.ResetDynamicState();

            return (Profile.LeftStick.CenterOffsetX, Profile.LeftStick.CenterOffsetY, Profile.LeftStick.DeadzoneRadius,
                    Profile.RightStick.CenterOffsetX, Profile.RightStick.CenterOffsetY, Profile.RightStick.DeadzoneRadius);
        }

        private void AnalyzeRingRobust(
            (double x, double y)[] ring,
            int count,
            object lockObj,
            double currentX,
            double currentY,
            double maxDriftThreshold,
            out double centerX,
            out double centerY,
            out double recommendedDeadzone,
            out double recommendedHysteresis,
            out double robustSigma)
        {
            double clampedCurX = Math.Clamp(currentX, -1.0, 1.0);
            double clampedCurY = Math.Clamp(currentY, -1.0, 1.0);

            int n = 0;
            lock (lockObj)
            {
                int copyCount = Math.Min(count, ring.Length);
                for (int i = 0; i < copyCount; i++)
                {
                    _scratchX[i] = ring[i].x;
                    _scratchY[i] = ring[i].y;
                }
                n = copyCount;
            }

            _scratchX[n] = clampedCurX;
            _scratchY[n] = clampedCurY;
            n++;

            double rawCenterX = clampedCurX;
            double rawCenterY = clampedCurY;
            robustSigma = 0.0;
            double p98Radius = 0.0;

            if (n >= 6)
            {
                Array.Sort(_scratchX, 0, n);
                Array.Sort(_scratchY, 0, n);
                double medX = ComputeMedianSorted(_scratchX, n);
                double medY = ComputeMedianSorted(_scratchY, n);

                int distCount = 0;
                lock (lockObj)
                {
                    int copyCount = Math.Min(count, ring.Length);
                    for (int i = 0; i < copyCount; i++)
                    {
                        double dx = ring[i].x - medX;
                        double dy = ring[i].y - medY;
                        _scratchDist[distCount++] = Math.Sqrt(dx * dx + dy * dy);
                    }
                }
                {
                    double dx = clampedCurX - medX;
                    double dy = clampedCurY - medY;
                    _scratchDist[distCount++] = Math.Sqrt(dx * dx + dy * dy);
                }

                Array.Sort(_scratchDist, 0, distCount);
                double mad = ComputeMedianSorted(_scratchDist, distCount);
                robustSigma = MadToSigma * mad;
                double inlierCutoff = Math.Max(0.05, 3.5 * robustSigma);

                double inlierSumX = 0;
                double inlierSumY = 0;
                int inlierCount = 0;
                int inlierDistCount = 0;

                lock (lockObj)
                {
                    int copyCount = Math.Min(count, ring.Length);
                    for (int i = 0; i < copyCount; i++)
                    {
                        double sx = ring[i].x;
                        double sy = ring[i].y;
                        double d = Math.Sqrt((sx - medX) * (sx - medX) + (sy - medY) * (sy - medY));
                        if (d <= inlierCutoff)
                        {
                            inlierSumX += sx;
                            inlierSumY += sy;
                            inlierCount++;
                        }
                    }
                }
                double curDist = Math.Sqrt((clampedCurX - medX) * (clampedCurX - medX) + (clampedCurY - medY) * (clampedCurY - medY));
                if (curDist <= inlierCutoff)
                {
                    inlierSumX += clampedCurX;
                    inlierSumY += clampedCurY;
                    inlierCount++;
                }

                if (inlierCount > 0)
                {
                    rawCenterX = inlierSumX / inlierCount;
                    rawCenterY = inlierSumY / inlierCount;
                }
                else
                {
                    rawCenterX = medX;
                    rawCenterY = medY;
                }

                lock (lockObj)
                {
                    int copyCount = Math.Min(count, ring.Length);
                    for (int i = 0; i < copyCount; i++)
                    {
                        double dx = ring[i].x - rawCenterX;
                        double dy = ring[i].y - rawCenterY;
                        double d = Math.Sqrt(dx * dx + dy * dy);
                        if (d <= inlierCutoff)
                            _scratchDist[inlierDistCount++] = d;
                    }
                }
                double curCenteredDist = Math.Sqrt((clampedCurX - rawCenterX) * (clampedCurX - rawCenterX) + (clampedCurY - rawCenterY) * (clampedCurY - rawCenterY));
                if (curCenteredDist <= inlierCutoff)
                    _scratchDist[inlierDistCount++] = curCenteredDist;

                if (inlierDistCount > 0)
                {
                    Array.Sort(_scratchDist, 0, inlierDistCount);
                    int p98Idx = Math.Clamp((int)Math.Ceiling(inlierDistCount * 0.98) - 1, 0, inlierDistCount - 1);
                    p98Radius = _scratchDist[p98Idx];
                }
            }

            double limit = Math.Clamp(maxDriftThreshold, 0.15, 0.45);
            double centerMag = Math.Sqrt(rawCenterX * rawCenterX + rawCenterY * rawCenterY);
            if (centerMag > limit && centerMag > 0)
            {
                double scale = limit / centerMag;
                rawCenterX *= scale;
                rawCenterY *= scale;
                centerMag = limit;
            }

            centerX = rawCenterX;
            centerY = rawCenterY;

            double margin = Math.Max(0.025, 0.02 + (centerMag * 0.08));
            double rawDz = Math.Max(p98Radius, 3.0 * robustSigma) + margin;
            recommendedDeadzone = Math.Clamp(Math.Round(Math.Max(0.04, rawDz), 2), 0.04, 0.25);
            recommendedHysteresis = Math.Clamp(Math.Round(0.006 + (robustSigma * 0.4), 4), 0.005, 0.020);
        }

        private static double ComputeMedianSorted(double[] sorted, int count)
        {
            if (count <= 0) return 0.0;
            int mid = count / 2;
            if ((count & 1) == 1) return sorted[mid];
            return (sorted[mid - 1] + sorted[mid]) * 0.5;
        }

        // ##== Real-Time Anti-Drift Processing Pipeline ==##
        public void Process(ControllerState state, out double outLeftX, out double outLeftY, out double outRightX, out double outRightY)
        {
            long nowTicks = Stopwatch.GetTimestamp();

            double rxLeftX = Math.Clamp(state.LeftThumbX + SimulatedLeftOffsetX, -1.0, 1.0);
            double rxLeftY = Math.Clamp(state.LeftThumbY + SimulatedLeftOffsetY, -1.0, 1.0);
            double rxRightX = Math.Clamp(state.RightThumbX + SimulatedRightOffsetX, -1.0, 1.0);
            double rxRightY = Math.Clamp(state.RightThumbY + SimulatedRightOffsetY, -1.0, 1.0);

            bool noInput = state.Buttons == 0 && state.LeftTrigger < 0.08 && state.RightTrigger < 0.08;

            ProcessStick(
                rxLeftX, rxLeftY, noInput, nowTicks,
                _leftRing, ref _leftHead, ref _leftCount,
                ref _leftSumX, ref _leftSumY, ref _leftSumSqX, ref _leftSumSqY, _leftLock,
                _leftMaxRadiusBuckets, ref _leftBucketCount, ref _leftBucketSumErr,
                Profile.LeftStick, LeftMetrics, ref _leftState,
                out outLeftX, out outLeftY);

            ProcessStick(
                rxRightX, rxRightY, noInput, nowTicks,
                _rightRing, ref _rightHead, ref _rightCount,
                ref _rightSumX, ref _rightSumY, ref _rightSumSqX, ref _rightSumSqY, _rightLock,
                _rightMaxRadiusBuckets, ref _rightBucketCount, ref _rightBucketSumErr,
                Profile.RightStick, RightMetrics, ref _rightState,
                out outRightX, out outRightY);
        }

        private void ProcessStick(
            double rawX,
            double rawY,
            bool noInput,
            long nowTicks,
            (double x, double y)[] ring,
            ref int head,
            ref int count,
            ref double sumX,
            ref double sumY,
            ref double sumSqX,
            ref double sumSqY,
            object lockObj,
            double[] buckets,
            ref int bucketCount,
            ref double bucketSumErr,
            AxisSettings settings,
            StickDriftMetrics metrics,
            ref StickState state,
            out double outX,
            out double outY)
        {
            double dt = DefaultDt;
            if (state.LastSampleTicks > 0 && nowTicks > state.LastSampleTicks)
            {
                dt = Math.Clamp((double)(nowTicks - state.LastSampleTicks) / Stopwatch.Frequency, MinDt, MaxDt);
            }
            state.LastSampleTicks = nowTicks;

            double vel = 0.0;
            if (state.HasLastRaw)
            {
                double dvx = rawX - state.LastRawX;
                double dvy = rawY - state.LastRawY;
                vel = Math.Sqrt(dvx * dvx + dvy * dvy);
            }
            state.LastRawX = rawX;
            state.LastRawY = rawY;
            state.HasLastRaw = true;

            UpdateHistoryRing(ring, ref head, ref count, ref sumX, ref sumY, ref sumSqX, ref sumSqY, ref state.UpdatesSinceRecompute, lockObj, rawX, rawY);

            if (settings.AutoCalibrate && settings.EnableAdaptiveRecentering && noInput)
            {
                UpdateAdaptiveCenter(count, sumX, sumY, sumSqX, sumSqY, lockObj, rawX, rawY, vel, settings, metrics, ref state);
            }
            else
            {
                state.StationarySamples = 0;
            }

            UpdateCircularityMetrics(rawX, rawY, buckets, ref bucketCount, ref bucketSumErr, metrics);

            ApplyCorrection(rawX, rawY, settings, ref state.InDeadzone, out double corrX, out double corrY);
            metrics.IsInDeadzone = state.InDeadzone;

            if (settings.EnableSnapbackGuard)
            {
                ApplySnapbackGuard(ref corrX, ref corrY, nowTicks, ref state, metrics);
            }

            if (settings.EnableOneEuroFilter)
            {
                ApplyOneEuroSmoothing(corrX, corrY, dt, settings.FilterMinCutoff, settings.FilterBeta, ref state.EuroX, ref state.EuroY, out outX, out outY);
            }
            else
            {
                if (corrX == 0 && corrY == 0)
                {
                    state.EuroX.Reset();
                    state.EuroY.Reset();
                }
                outX = corrX;
                outY = corrY;
            }
        }

        private void UpdateAdaptiveCenter(
            int count,
            double sumX,
            double sumY,
            double sumSqX,
            double sumSqY,
            object lockObj,
            double rawX,
            double rawY,
            double vel,
            AxisSettings settings,
            StickDriftMetrics metrics,
            ref StickState state)
        {
            bool isUncalibrated = settings.CenterOffsetX == 0 && settings.CenterOffsetY == 0;
            double distFromCenter = Math.Sqrt(
                (rawX - settings.CenterOffsetX) * (rawX - settings.CenterOffsetX) +
                (rawY - settings.CenterOffsetY) * (rawY - settings.CenterOffsetY));

            double allowBand = Math.Max(0.08, settings.DeadzoneRadius * 1.4);
            double limit = Math.Clamp(settings.MaxDriftThreshold, 0.15, 0.45);
            double rawMag = Math.Sqrt(rawX * rawX + rawY * rawY);

            bool nearCenter = isUncalibrated ? rawMag <= limit : distFromCenter <= allowBand;
            if (nearCenter && vel <= 0.015)
            {
                if (state.StationarySamples < int.MaxValue)
                    state.StationarySamples++;
            }
            else
            {
                state.StationarySamples = 0;
                return;
            }

            int requiredDwell = isUncalibrated ? _windowSize : _windowSize * 2;
            if (state.StationarySamples < requiredDwell || count < _windowSize)
                return;

            double meanX;
            double meanY;
            double noiseVariance;
            lock (lockObj)
            {
                meanX = sumX / count;
                meanY = sumY / count;
                double varX = Math.Max(0.0, (sumSqX / count) - (meanX * meanX));
                double varY = Math.Max(0.0, (sumSqY / count) - (meanY * meanY));
                noiseVariance = varX + varY;
            }

            if (noiseVariance >= 0.00008)
                return;

            double meanDist = Math.Sqrt(meanX * meanX + meanY * meanY);
            if (meanDist > limit)
                return;

            metrics.RestingNoiseVariance = noiseVariance;

            if (isUncalibrated)
            {
                settings.CenterOffsetX = meanX;
                settings.CenterOffsetY = meanY;
            }
            else
            {
                const double alpha = 0.015;
                const double maxStep = 0.002;
                double stepX = Math.Clamp((meanX - settings.CenterOffsetX) * alpha, -maxStep, maxStep);
                double stepY = Math.Clamp((meanY - settings.CenterOffsetY) * alpha, -maxStep, maxStep);
                settings.CenterOffsetX += stepX;
                settings.CenterOffsetY += stepY;
            }

            metrics.CenterOffsetX = settings.CenterOffsetX;
            metrics.CenterOffsetY = settings.CenterOffsetY;
            metrics.DriftCorrectionSamples++;
        }

        private static void ApplySnapbackGuard(
            ref double x,
            ref double y,
            long nowTicks,
            ref StickState state,
            StickDriftMetrics metrics)
        {
            double mag = Math.Sqrt(x * x + y * y);

            if (mag >= SnapbackPeakThreshold)
            {
                state.PeakDirX = x / mag;
                state.PeakDirY = y / mag;
                state.PeakMag = mag;
                state.PeakTicks = nowTicks;
                state.DeadzoneEnteredTicks = 0;
                state.SuppressingSnapback = false;
                return;
            }

            if (mag == 0)
            {
                if (state.DeadzoneEnteredTicks == 0)
                {
                    state.DeadzoneEnteredTicks = nowTicks;
                }
                else if ((nowTicks - state.DeadzoneEnteredTicks) >= SnapbackSettleTicks)
                {
                    state.PeakMag = 0;
                    state.SuppressingSnapback = false;
                }
                return;
            }

            state.DeadzoneEnteredTicks = 0;

            if (state.PeakMag >= SnapbackPeakThreshold && (nowTicks - state.PeakTicks) <= SnapbackWindowTicks)
            {
                double dot = (x * state.PeakDirX) + (y * state.PeakDirY);
                if (dot < -0.15 * mag && mag <= SnapbackCeiling)
                {
                    state.SuppressingSnapback = true;
                    state.EuroX.Reset();
                    state.EuroY.Reset();
                    x = 0;
                    y = 0;
                    metrics.SnapbackSuppressCount++;
                    return;
                }
                if (mag > SnapbackCeiling)
                {
                    state.PeakMag = 0;
                    state.SuppressingSnapback = false;
                }
            }
            else if (state.PeakMag > 0 && (nowTicks - state.PeakTicks) > SnapbackWindowTicks)
            {
                state.PeakMag = 0;
                state.SuppressingSnapback = false;
            }
        }

        private static void ApplyOneEuroSmoothing(
            double targetX,
            double targetY,
            double dt,
            double minCutoff,
            double beta,
            ref OneEuroAxis euroX,
            ref OneEuroAxis euroY,
            out double outX,
            out double outY)
        {
            if (targetX == 0 && targetY == 0)
            {
                euroX.Reset();
                euroY.Reset();
                outX = 0;
                outY = 0;
                return;
            }

            double clampedCutoff = Math.Clamp(minCutoff, 0.25, 30.0);
            double clampedBeta = Math.Clamp(beta, 0.0, 5.0);

            outX = Math.Clamp(FilterOneEuroAxis(targetX, dt, clampedCutoff, clampedBeta, ref euroX), -1.0, 1.0);
            outY = Math.Clamp(FilterOneEuroAxis(targetY, dt, clampedCutoff, clampedBeta, ref euroY), -1.0, 1.0);
        }

        private static double FilterOneEuroAxis(double x, double dt, double minCutoff, double beta, ref OneEuroAxis state)
        {
            if (!state.Initialized || Math.Abs(x - state.LastFiltered) >= FlickBypassThreshold)
            {
                state.LastFiltered = x;
                state.LastDeriv = 0;
                state.Initialized = true;
                return x;
            }

            double dx = (x - state.LastFiltered) / dt;
            double dAlpha = ComputeOneEuroAlpha(DerivativeCutoffHz, dt);
            state.LastDeriv = dAlpha * dx + (1.0 - dAlpha) * state.LastDeriv;

            double cutoff = minCutoff + beta * Math.Abs(state.LastDeriv);
            double alpha = ComputeOneEuroAlpha(cutoff, dt);
            state.LastFiltered = alpha * x + (1.0 - alpha) * state.LastFiltered;
            return state.LastFiltered;
        }

        private static double ComputeOneEuroAlpha(double cutoffHz, double dt)
        {
            double tau = 1.0 / (2.0 * Math.PI * cutoffHz);
            return 1.0 / (1.0 + tau / dt);
        }

        private void UpdateHistoryRing(
            (double x, double y)[] ring,
            ref int head,
            ref int count,
            ref double sumX,
            ref double sumY,
            ref double sumSqX,
            ref double sumSqY,
            ref int updatesSinceRecompute,
            object lockObj,
            double x,
            double y)
        {
            lock (lockObj)
            {
                if (count >= _windowSize)
                {
                    double ox = ring[head].x;
                    double oy = ring[head].y;
                    sumX -= ox;
                    sumY -= oy;
                    sumSqX -= ox * ox;
                    sumSqY -= oy * oy;
                }
                else
                {
                    count++;
                }

                ring[head] = (x, y);
                sumX += x;
                sumY += y;
                sumSqX += x * x;
                sumSqY += y * y;

                head = (head + 1) % _windowSize;
                updatesSinceRecompute++;

                if (updatesSinceRecompute >= _windowSize)
                {
                    double exactSumX = 0, exactSumY = 0, exactSumSqX = 0, exactSumSqY = 0;
                    for (int i = 0; i < count; i++)
                    {
                        double rx = ring[i].x;
                        double ry = ring[i].y;
                        exactSumX += rx;
                        exactSumY += ry;
                        exactSumSqX += rx * rx;
                        exactSumSqY += ry * ry;
                    }
                    sumX = exactSumX;
                    sumY = exactSumY;
                    sumSqX = exactSumSqX;
                    sumSqY = exactSumSqY;
                    updatesSinceRecompute = 0;
                }
            }
        }

        private void UpdateCircularityMetrics(double x, double y, double[] buckets, ref int bucketCount, ref double bucketSumErr, StickDriftMetrics metrics)
        {
            double r = Math.Sqrt(x * x + y * y);
            if (r > metrics.ObservedMaxRadius)
            {
                metrics.ObservedMaxRadius = Math.Min(1.0, r);
            }
            if (r < 0.70) return;

            double angleRad = Math.Atan2(y, x);
            if (angleRad < 0) angleRad += 2 * Math.PI;
            int deg = Math.Clamp((int)(angleRad * 180.0 / Math.PI), 0, 359);

            double instantError = Math.Abs(r - 1.0) * 100.0;
            metrics.LiveCircularityError = Math.Round(instantError, 1);

            if (r > buckets[deg])
            {
                if (buckets[deg] > 0)
                {
                    bucketSumErr -= Math.Abs(buckets[deg] - 1.0) * 100.0;
                }
                else
                {
                    bucketCount++;
                }

                buckets[deg] = r;
                bucketSumErr += instantError;

                if (bucketCount > 0)
                {
                    double avgErr = bucketSumErr / bucketCount;
                    metrics.AverageCircularityError = Math.Round(avgErr, 1);
                    if (avgErr < metrics.MinCircularityError) metrics.MinCircularityError = Math.Round(avgErr, 1);
                    if (avgErr > metrics.MaxCircularityError) metrics.MaxCircularityError = Math.Round(avgErr, 1);
                }
            }
        }

        private static void ApplyCorrection(double inX, double inY, AxisSettings settings, ref bool inDeadzone, out double outX, out double outY)
        {
            double rawX = inX - settings.CenterOffsetX;
            double rawY = inY - settings.CenterOffsetY;

            double spanX = rawX >= 0
                ? Math.Max(0.25, 1.0 - settings.CenterOffsetX)
                : Math.Max(0.25, 1.0 + settings.CenterOffsetX);
            double spanY = rawY >= 0
                ? Math.Max(0.25, 1.0 - settings.CenterOffsetY)
                : Math.Max(0.25, 1.0 + settings.CenterOffsetY);

            double x = Math.Clamp(rawX / spanX, -1.0, 1.0);
            double y = Math.Clamp(rawY / spanY, -1.0, 1.0);

            double axialX = Math.Clamp(settings.AxialDeadzoneX, 0.0, 0.99);
            double axialY = Math.Clamp(settings.AxialDeadzoneY, 0.0, 0.99);

            if (Math.Abs(x) < axialX) x = 0;
            else x = (Math.Abs(x) - axialX) / (1.0 - axialX) * Math.Sign(x);

            if (Math.Abs(y) < axialY) y = 0;
            else y = (Math.Abs(y) - axialY) / (1.0 - axialY) * Math.Sign(y);

            double r = Math.Sqrt(x * x + y * y);
            double innerDz = Math.Clamp(settings.DeadzoneRadius, 0.0, 0.99);
            double hyst = Math.Clamp(settings.DeadzoneHysteresis, 0.0, 0.05);
            double enterDz = Math.Min(0.99, innerDz + hyst);
            double exitDz = Math.Max(0.0, innerDz - hyst);

            if (r == 0)
            {
                inDeadzone = true;
                outX = 0;
                outY = 0;
                return;
            }

            if (inDeadzone)
            {
                if (r <= enterDz)
                {
                    outX = 0;
                    outY = 0;
                    return;
                }
                inDeadzone = false;
            }
            else if (r <= exitDz)
            {
                inDeadzone = true;
                outX = 0;
                outY = 0;
                return;
            }

            double outerDz = Math.Clamp(settings.OuterDeadzone, exitDz + 0.001, 1.0);
            double rClamped = Math.Min(r, outerDz);
            double range = outerDz - exitDz;
            double scale = Math.Clamp((rClamped - exitDz) / range, 0.0, 1.0);

            if (settings.AntiDeadzone > 0 && scale > 0)
                scale = settings.AntiDeadzone + (1.0 - settings.AntiDeadzone) * scale;

            scale = settings.CurveType switch
            {
                ResponseCurveType.Aggressive => Math.Pow(scale, 0.7),
                ResponseCurveType.Smooth => scale * scale * (3 - 2 * scale),
                _ => scale
            };

            scale = Math.Clamp(scale * settings.Sensitivity, 0.0, 1.0);

            outX = Math.Clamp((x / r) * scale, -1.0, 1.0);
            outY = Math.Clamp((y / r) * scale, -1.0, 1.0);
        }
    }
}
