using System;
using System.Collections.Generic;
using System.Diagnostics;
using Fanben.BrickPlugin.Core.Algorithms;
using Fanben.BrickPlugin.Core.Models;
using Fanben.BrickPlugin.Core.StartPoint;
using AreaAnalyzerService = Fanben.BrickPlugin.Core.AreaAnalyzer.AreaAnalyzer;
using CutOptimizerService = Fanben.BrickPlugin.Core.CutOptimizer.CutOptimizer;

namespace Fanben.BrickPlugin.Core.Algorithms
{
    /// <summary>
    /// 排砖引擎 — 主入口，编排整个排砖流程
    /// </summary>
    public class BrickLayoutEngine
    {
        private readonly Dictionary<LayoutPattern, IPatternStrategy> _strategies;
        private readonly StartPointResolver _startPointResolver;
        private readonly CutOptimizerService _cutOptimizer;
        private readonly AreaAnalyzerService _areaAnalyzer;

        public BrickLayoutEngine()
        {
            _startPointResolver = new StartPointResolver();
            _cutOptimizer = new CutOptimizerService();
            _areaAnalyzer = new AreaAnalyzerService();

            _strategies = new Dictionary<LayoutPattern, IPatternStrategy>
            {
                [LayoutPattern.Straight] = new StraightPattern(),
                [LayoutPattern.BrickBond] = new BrickBondPattern(),
                [LayoutPattern.Herringbone] = new HerringbonePattern(),
                [LayoutPattern.Diagonal] = new DiagonalPattern()
            };
        }

        /// <summary>
        /// 执行排砖计算
        /// </summary>
        public LayoutResult Execute(LayoutRequest request)
        {
            var sw = Stopwatch.StartNew();
            var result = new LayoutResult { Request = request };

            try
            {
                // 校验输入
                if (request == null)
                    throw new ArgumentNullException(nameof(request), "排砖请求不能为空");
                if (request.Regions == null || request.Regions.Count == 0)
                    throw new ArgumentException("没有指定排砖区域");
                if (request.BrickSpec == null)
                    throw new ArgumentException("没有指定砖规格");
                if (!IsPositiveFinite(request.BrickSpec.Length) || !IsPositiveFinite(request.BrickSpec.Width))
                    throw new ArgumentException("砖规格长宽必须大于 0");

                request.JointSetting = request.JointSetting ?? new JointSetting();
                if (request.JointSetting.HorizontalJoint < 0 || request.JointSetting.VerticalJoint < 0)
                    throw new ArgumentException("灰缝宽度不能为负数");

                // 确保包围盒已计算
                foreach (var region in request.Regions)
                {
                    if (region == null)
                        throw new ArgumentException("排砖区域不能为空");
                    if (region.BoundaryPoints != null && region.BoundaryPoints.Count > 0)
                        region.BoundingBox = _areaAnalyzer.ComputeBoundingBox(region.BoundaryPoints);
                    if (region.BoundingBox.Width <= 0 || region.BoundingBox.Height <= 0)
                        throw new ArgumentException($"排砖区域[{region.Name ?? "未命名"}]边界无效");
                }

                // 获取排砖策略
                if (!_strategies.TryGetValue(request.Pattern, out var strategy))
                    throw new NotSupportedException($"不支持的铺贴方式: {request.Pattern}");

                // 设置工字铺参数
                if (strategy is BrickBondPattern brickBond)
                    brickBond.OffsetRatio = request.BrickBondOffset;

                // 对每个区域执行排砖
                var allPlacements = new List<BrickPlacement>();

                foreach (var region in request.Regions)
                {
                    var effectiveRegion = CreateEffectiveRegion(region, request.AvoidanceMode);

                    // 计算起铺点
                    var startPoint = _startPointResolver.Resolve(
                        effectiveRegion, request.BrickSpec, request.JointSetting,
                        request.StartPointMode, request.CornerDirection,
                        request.ManualStartPoint);

                    // 执行排版
                    var regionPlacements = strategy.Layout(
                        effectiveRegion, request.BrickSpec, request.JointSetting, startPoint);

                    allPlacements.AddRange(FilterToRegionBoundary(regionPlacements, effectiveRegion));
                }

                ReassignIds(allPlacements);

                // 切割优化
                var (optimized, cutRecords) = _cutOptimizer.Optimize(
                    allPlacements, request.BrickSpec,
                    NormalizeRatio(request.MinCutRatio, 1.0 / 3.0),
                    request.CutMode);

                // 生成材料统计
                var summary = _cutOptimizer.GenerateSummary(
                    optimized, cutRecords, request.BrickSpec);

                result.Placements = optimized;
                result.MaterialSummary = summary;
                result.Success = true;
            }
            catch (Exception ex)
            {
                result.Success = false;
                result.ErrorMessage = ex.Message;
            }

            sw.Stop();
            result.ExecutionTimeMs = sw.ElapsedMilliseconds;
            return result;
        }

        /// <summary>
        /// 为墙砖模式自动识别门窗洞口
        /// </summary>
        public void AnalyzeWallOpenings(TileRegion wallRegion,
            List<List<Point2D>> innerPolylines)
        {
            if (wallRegion == null)
                throw new ArgumentNullException(nameof(wallRegion));
            wallRegion.Openings = _areaAnalyzer.DetectOpenings(wallRegion, innerPolylines);
        }

        private TileRegion CreateEffectiveRegion(TileRegion region, AvoidanceMode mode)
        {
            return new TileRegion
            {
                Name = region.Name,
                TileType = region.TileType,
                BoundaryPoints = region.BoundaryPoints ?? new List<Point2D>(),
                BoundingBox = region.BoundingBox,
                Openings = UsesOpenings(mode) ? (region.Openings ?? new List<OpeningInfo>()) : new List<OpeningInfo>(),
                ManualAvoidanceZones = UsesManualZones(mode)
                    ? (region.ManualAvoidanceZones ?? new List<Rect2D>())
                    : new List<Rect2D>()
            };
        }

        private static bool UsesOpenings(AvoidanceMode mode) =>
            mode == AvoidanceMode.AutoDetect || mode == AvoidanceMode.Both;

        private static bool UsesManualZones(AvoidanceMode mode) =>
            mode == AvoidanceMode.ManualSpecify || mode == AvoidanceMode.Both;

        private List<BrickPlacement> FilterToRegionBoundary(List<BrickPlacement> placements, TileRegion region)
        {
            if (placements == null || placements.Count == 0)
                return new List<BrickPlacement>();
            if (region.BoundaryPoints == null || region.BoundaryPoints.Count < 3)
                return placements;

            var filtered = new List<BrickPlacement>();
            foreach (var placement in placements)
            {
                var center = new Point2D(
                    placement.Position.X + placement.ActualLength / 2.0,
                    placement.Position.Y + placement.ActualWidth / 2.0);
                if (_areaAnalyzer.IsPointInsidePolygon(center, region.BoundaryPoints) ||
                    IsPointOnPolygonBoundary(center, region.BoundaryPoints))
                {
                    filtered.Add(placement);
                }
            }

            return filtered;
        }

        private static void ReassignIds(List<BrickPlacement> placements)
        {
            if (placements == null) return;
            for (int i = 0; i < placements.Count; i++)
                placements[i].Id = i + 1;
        }

        private static double NormalizeRatio(double value, double fallback)
        {
            if (!IsPositiveFinite(value))
                return fallback;
            if (value > 1.0)
                return 1.0;
            return value;
        }

        private static bool IsPointOnPolygonBoundary(Point2D point, List<Point2D> polygon)
        {
            const double tolerance = 0.001;
            for (int i = 0; i < polygon.Count; i++)
            {
                var a = polygon[i];
                var b = polygon[(i + 1) % polygon.Count];
                if (DistanceToSegment(point, a, b) <= tolerance)
                    return true;
            }

            return false;
        }

        private static double DistanceToSegment(Point2D point, Point2D a, Point2D b)
        {
            double dx = b.X - a.X;
            double dy = b.Y - a.Y;
            if (Math.Abs(dx) < 0.0000001 && Math.Abs(dy) < 0.0000001)
                return point.DistanceTo(a);

            double t = ((point.X - a.X) * dx + (point.Y - a.Y) * dy) / (dx * dx + dy * dy);
            if (t < 0) t = 0;
            if (t > 1) t = 1;

            var projection = new Point2D(a.X + t * dx, a.Y + t * dy);
            return point.DistanceTo(projection);
        }

        private static bool IsPositiveFinite(double value) =>
            value > 0 && !double.IsNaN(value) && !double.IsInfinity(value);
    }
}
