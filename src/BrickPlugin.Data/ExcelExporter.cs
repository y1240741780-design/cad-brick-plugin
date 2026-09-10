using System;
using System.Collections.Generic;
using System.IO;
using Fanben.BrickPlugin.Core.Models;

namespace Fanben.BrickPlugin.Data
{
    /// <summary>
    /// 统计导出器。为避免 CAD 加载时依赖额外 Excel 组件，这里导出为 CSV。
    /// </summary>
    public class ExcelExporter
    {
        /// <summary>
        /// 导出排砖结果。保留原方法名以兼容 CAD 层调用，实际输出为 CSV 文件。
        /// </summary>
        public bool ExportToExcel(LayoutResult result, string filePath)
        {
            if (result == null || string.IsNullOrWhiteSpace(filePath))
                return false;

            try
            {
                return ExportToCsvFallback(result, NormalizeCsvPath(filePath));
            }
            catch
            {
                return false;
            }
        }

        private bool ExportToCsvFallback(LayoutResult result, string filePath)
        {
            EnsureOutputDirectory(filePath);

            using (var writer = new StreamWriter(filePath, false, System.Text.Encoding.UTF8))
            {
                var summary = result.MaterialSummary ?? new MaterialSummary { SpecName = "无数据" };

                writer.WriteLine("材料汇总");
                writer.WriteLine("规格,整砖数,切割砖数,总用量,总面积(m²),废料面积(m²),损耗率(%)");
                writer.WriteLine($"{EscapeCsv(summary.SpecName)},{summary.WholeBrickCount},{summary.CutBrickCount}," +
                    $"{summary.TotalCount},{summary.TotalArea:F2},{summary.WasteArea:F2},{summary.WasteRate:F1}");

                writer.WriteLine();
                writer.WriteLine("切割明细");
                writer.WriteLine("砖编号,原始长(mm),原始宽(mm),切割长(mm),切割宽(mm),废料面积(mm²)");
                foreach (var cr in summary.CutRecords ?? new List<CutRecord>())
                {
                    writer.WriteLine($"{cr.BrickId},{cr.OriginalLength:F1},{cr.OriginalWidth:F1}," +
                        $"{cr.CutLength:F1},{cr.CutWidth:F1},{cr.WasteArea:F1}");
                }

                writer.WriteLine();
                writer.WriteLine("排版数据");
                writer.WriteLine("砖编号,区域,X,Y,旋转,长,宽,切割,行,列");
                foreach (var p in result.Placements ?? new List<BrickPlacement>())
                {
                    writer.WriteLine($"{p.Id},{EscapeCsv(p.RegionName)},{p.Position.X:F1},{p.Position.Y:F1}," +
                        $"{p.Rotation:F1},{p.ActualLength:F1},{p.ActualWidth:F1},{(p.IsCut ? "是" : "否")},{p.Row},{p.Column}");
                }
            }

            return true;
        }

        private static string NormalizeCsvPath(string filePath)
        {
            var ext = Path.GetExtension(filePath);
            if (string.Equals(ext, ".csv", StringComparison.OrdinalIgnoreCase))
                return filePath;

            return Path.ChangeExtension(filePath, ".csv");
        }

        private static void EnsureOutputDirectory(string filePath)
        {
            var dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrWhiteSpace(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);
        }

        private static string EscapeCsv(string value)
        {
            if (string.IsNullOrEmpty(value))
                return string.Empty;
            if (value.IndexOfAny(new[] { ',', '"', '\r', '\n' }) < 0)
                return value;
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }
    }
}
