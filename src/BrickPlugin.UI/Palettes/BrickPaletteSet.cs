using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.Windows;
using Fanben.BrickPlugin.CAD.AutoCAD;
using Fanben.BrickPlugin.Core.Algorithms;
using Fanben.BrickPlugin.Core.AreaAnalyzer;
using Fanben.BrickPlugin.Core.Models;

namespace Fanben.BrickPlugin.UI.Palettes
{
    /// <summary>
    /// AutoCAD PaletteSet 包装器 — 将 WinForm 面板集成为可停靠面板
    /// </summary>
    public class BrickPaletteSet
    {
        private static PaletteSet _paletteSet;
        private static MainPalette _mainPalette;
        private static bool _isShown = false;

        /// <summary>
        /// 显示/切换面板可见性
        /// </summary>
        public static void Show()
        {
            if (_isShown && _paletteSet != null)
            {
                _paletteSet.Visible = !_paletteSet.Visible;
                return;
            }

            _paletteSet = new PaletteSet("🧱 CAD 排砖插件", new Guid("B1C2D3E4-5000-4000-9000-000000000001"))
            {
                Style = PaletteSetStyles.NameEditable |
                        PaletteSetStyles.ShowPropertiesMenu |
                        PaletteSetStyles.ShowAutoHideButton |
                        PaletteSetStyles.ShowCloseButton,
                MinimumSize = new System.Drawing.Size(300, 400),
                TitleBarLocation = PaletteSetTitleBarLocation.Left
            };

            _mainPalette = new MainPalette();
            _mainPalette.StartClicked += OnStartBrickLayout;

            _paletteSet.Add("排砖设置", _mainPalette);
            _paletteSet.Visible = true;
            _paletteSet.Size = new System.Drawing.Size(300, 750);
            _isShown = true;

        }

        /// <summary>
        /// 面板中点击"开始排砖"时触发
        /// </summary>
        private static void OnStartBrickLayout(object sender, EventArgs e)
        {
            var doc = Application.DocumentManager.MdiActiveDocument;
            var ed = doc.Editor;

            try
            {
                var request = _mainPalette.BuildRequest();

                // 选择闭合多段线
                ed.WriteMessage("\n选择排砖区域边界多段线（闭合）...");
                var selSvc = new AcadSelectionService();
                var boundaries = selSvc.SelectClosedPolylines("选择区域边界多段线");

                if (boundaries.Count == 0)
                {
                    ed.WriteMessage("\n❌ 未选择有效的闭合多段线");
                    return;
                }

                if (request.StartPointMode == StartPointMode.Manual)
                {
                    request.ManualStartPoint = selSvc.PickPoint("指定起铺点");
                    if (request.ManualStartPoint == null)
                    {
                        ed.WriteMessage("\n⚠️ 未指定起铺点，已改为居中起铺");
                        request.StartPointMode = StartPointMode.Center;
                    }
                }

                // 构建区域
                var region = new TileRegion
                {
                    Name = "排砖区域",
                    TileType = _mainPalette.SelectedTileType,
                    BoundaryPoints = boundaries[0]
                };
                var areaAnalyzer = new AreaAnalyzer();
                region.BoundingBox = areaAnalyzer.ComputeBoundingBox(region.BoundaryPoints);

                List<List<Point2D>> openings = null;

                // 如果是墙砖且开启了避让，选择门窗洞口
                if (region.TileType == TileType.Wall && request.AvoidanceMode != AvoidanceMode.None)
                {
                    ed.WriteMessage("\n选择门窗洞口多段线（无则按 ESC 跳过）...");
                    openings = selSvc.SelectOpeningPolylines("选择门窗洞口多段线");
                    if (openings != null && openings.Count > 0)
                    {
                        region.Openings = areaAnalyzer.DetectOpenings(region, openings);
                    }
                }

                request.Regions.Add(region);

                if (_mainPalette.Is3DEnabled && region.TileType == TileType.Wall)
                {
                    Execute3DWallLayout(ed, request, region, openings);
                    return;
                }

                // 执行排砖
                var engine = new BrickLayoutEngine();
                var result = engine.Execute(request);

                if (!result.Success)
                {
                    ed.WriteMessage($"\n❌ 排砖失败: {result.ErrorMessage}");
                    return;
                }

                ed.WriteMessage($"\n✅ 排砖完成! 共 {result.Placements.Count} 块砖, 耗时 {result.ExecutionTimeMs}ms");

                var drawingSvc = new AcadDrawingService();

                using (doc.LockDocument())
                {
                    // 绘制
                    var layerSvc = new AcadLayerService();
                    EnsureLayers(layerSvc);

                    if (request.Presentation.HasFlag(PresentationStyle.Outline))
                        drawingSvc.DrawBrickOutlines(result.Placements, AcadDrawingService.Layers.Outline);

                    if (request.Presentation.HasFlag(PresentationStyle.Block))
                    {
                        int idx = 0;
                        string blockPrefix = $"B_{DateTime.Now:HHmmssfff}";
                        foreach (var p in result.Placements)
                            drawingSvc.CreateBrickBlock(p, $"{blockPrefix}_{idx++}", AcadDrawingService.Layers.Outline);
                    }

                    if (request.Presentation.HasFlag(PresentationStyle.Hatch))
                        foreach (var p in result.Placements)
                            drawingSvc.CreateBrickHatch(p, "ANSI31", AcadDrawingService.Layers.Hatch);

                    if (_mainPalette.Is3DEnabled && region.TileType == TileType.Floor)
                    {
                        var drawing3D = new Acad3DDrawingService();
                        drawing3D.CreateFloorBrickExtrusions(result.Placements,
                            request.BrickSpec.Thickness, Acad3DDrawingService.Layers3D.Floor3D);
                    }

                    // 统计表
                    var summary = result.MaterialSummary;
                    ed.WriteMessage($"\n📊 {summary.SpecName} | 整:{summary.WholeBrickCount} 切:{summary.CutBrickCount} | 损耗:{summary.WasteRate:F1}%");

                    var insertPt = new Point2D(
                        region.BoundingBox.MaxX + 500, region.BoundingBox.MaxY);
                    drawingSvc.CreateMaterialTable(insertPt, summary);
                }

                // Excel
                string excelPath = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                    $"排砖统计_{DateTime.Now:yyyyMMdd_HHmmss}.csv");
                drawingSvc.ExportToExcel(result, excelPath);
                ed.WriteMessage($"\n📁 导出: {excelPath}");
            }
            catch (Exception ex)
            {
                ed.WriteMessage($"\n❌ 排砖异常: {ex.Message}");
            }
        }

        private static void Execute3DWallLayout(Autodesk.AutoCAD.EditorInput.Editor ed,
            LayoutRequest request, TileRegion region, List<List<Point2D>> openingPolys)
        {
            var settings3D = _mainPalette.Build3DRequest();
            var wallSettings = settings3D.WallRegions.Count > 0
                ? settings3D.WallRegions[0]
                : new Wall3DRegion();

            var wallRegion = new Wall3DRegion
            {
                Name = region.Name,
                BoundaryPoints = region.BoundaryPoints,
                BoundingBox = region.BoundingBox,
                WallHeight = wallSettings.WallHeight,
                WallThickness = wallSettings.WallThickness,
                VerticalStart = wallSettings.VerticalStart
            };

            var areaAnalyzer = new AreaAnalyzer();
            if (openingPolys != null)
            {
                foreach (var poly in openingPolys)
                {
                    var box = areaAnalyzer.ComputeBoundingBox(poly);
                    wallRegion.Openings3D.Add(new Opening3DInfo
                    {
                        Name = $"洞口{wallRegion.Openings3D.Count + 1}",
                        Boundary = box,
                        BottomZ = 0,
                        TopZ = box.Height > 1500 ? Math.Min(2100, wallRegion.TopZ) : Math.Min(box.Height, wallRegion.TopZ),
                        Type = box.Height > 1500 ? "门" : "窗"
                    });
                }
            }

            var request3D = new Layout3DRequest
            {
                Layout2D = CloneLayoutSettings(request),
                WallRegions = new System.Collections.Generic.List<Wall3DRegion> { wallRegion },
                VerticalStart = settings3D.VerticalStart,
                PreciseTrim = settings3D.PreciseTrim,
                Presentation = request.Presentation
            };

            ed.WriteMessage($"\n⏳ 3D排砖计算中... 墙高:{wallRegion.WallHeight}mm 墙厚:{wallRegion.WallThickness}mm");
            var result = new Wall3DLayoutEngine().Execute(request3D);
            if (!result.Success)
            {
                ed.WriteMessage($"\n❌ 3D排砖失败: {result.ErrorMessage}");
                return;
            }

            var doc = Application.DocumentManager.MdiActiveDocument;
            using (doc.LockDocument())
            {
                var drawing3D = new Acad3DDrawingService();
                var layerSvc = new AcadLayerService();
                EnsureLayers(layerSvc);
                layerSvc.EnsureLayer(Acad3DDrawingService.Layers3D.Wall3D, 150);
                layerSvc.EnsureLayer(Acad3DDrawingService.Layers3D.Floor3D, 40);
                layerSvc.EnsureLayer(Acad3DDrawingService.Layers3D.Opening3D, 2);

                if (request3D.PreciseTrim && wallRegion.Openings3D.Count > 0)
                    drawing3D.PreciseTrimWallBricks(result.WallPlacements, wallRegion.Openings3D,
                        Acad3DDrawingService.Layers3D.Wall3D);
                else
                    drawing3D.CreateWallBrickSolids(result.WallPlacements, Acad3DDrawingService.Layers3D.Wall3D);
            }

            var summary = result.MaterialSummary;
            ed.WriteMessage($"\n✅ 3D排砖完成! 墙砖:{result.WallPlacements.Count}块 | " +
                $"整砖:{summary.WholeBrickCount} 切割:{summary.CutBrickCount} 损耗:{summary.WasteRate:F1}%");
        }

        private static LayoutRequest CloneLayoutSettings(LayoutRequest request)
        {
            return new LayoutRequest
            {
                BrickSpec = request.BrickSpec,
                JointSetting = request.JointSetting,
                Pattern = request.Pattern,
                StartPointMode = request.StartPointMode,
                CornerDirection = request.CornerDirection,
                ManualStartPoint = request.ManualStartPoint,
                AvoidanceMode = request.AvoidanceMode,
                CutMode = request.CutMode,
                MinCutRatio = request.MinCutRatio,
                BrickBondOffset = request.BrickBondOffset,
                Presentation = request.Presentation
            };
        }

        private static void EnsureLayers(AcadLayerService layerSvc)
        {
            layerSvc.EnsureLayer(AcadDrawingService.Layers.Outline, 7);
            layerSvc.EnsureLayer(AcadDrawingService.Layers.Hatch, 8);
            layerSvc.EnsureLayer(AcadDrawingService.Layers.Joint, 9);
            layerSvc.EnsureLayer(AcadDrawingService.Layers.Cut, 1);
            layerSvc.EnsureLayer(AcadDrawingService.Layers.Annotation, 3);
            layerSvc.EnsureLayer(AcadDrawingService.Layers.Avoidance, 2);
        }
    }
}
