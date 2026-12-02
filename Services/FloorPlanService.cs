using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using PottaAPI.Models;
using Dapper;
using PottaAPI.Services.Interfaces;

namespace PottaAPI.Services
{
    /// <summary>
    /// Floor plan service implementation for mobile device operations.
    /// Provides read-only access to floor plans and their positioned elements.
    /// </summary>
    public class FloorPlanService : IFloorPlanService
    {
        private readonly string _connectionString;

        public FloorPlanService(IConnectionStringProvider connectionStringProvider)
        {
            _connectionString = connectionStringProvider.GetConnectionString();
        }

        #region Floor Plan Operations

        public async Task<List<FloorPlanListDto>> GetAllFloorPlansAsync()
        {
            using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync();

            var sql = @"
                SELECT 
                    fp.floorPlanId, 
                    fp.floorName, 
                    fp.floorNumber, 
                    fp.isActive,
                    fp.createdDate, 
                    fp.modifiedDate,
                    COUNT(fpe.floorPlanElementId) as elementCount
                FROM FloorPlans fp
                LEFT JOIN FloorPlanElements fpe ON fp.floorPlanId = fpe.floorPlanId
                WHERE fp.isActive = 1
                GROUP BY fp.floorPlanId, fp.floorName, fp.floorNumber, fp.isActive, fp.createdDate, fp.modifiedDate
                ORDER BY fp.floorNumber ASC";

            var floorPlans = await connection.QueryAsync<FloorPlanListDto>(sql);
            return floorPlans.ToList();
        }

        public async Task<FloorPlanDetailDto?> GetFloorPlanByIdAsync(string floorPlanId)
        {
            using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync();
            return await LoadFloorPlanDetailAsync(connection, floorPlanId);
        }

        public async Task<List<FloorPlanDetailDto>> GetFloorPlansWithElementsAsync()
        {
            using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync();

            var listSql = @"
                SELECT floorPlanId
                FROM FloorPlans
                WHERE isActive = 1
                ORDER BY floorNumber ASC";

            var ids = (await connection.QueryAsync<string>(listSql)).ToList();
            var results = new List<FloorPlanDetailDto>(ids.Count);

            foreach (var id in ids)
            {
                var detail = await LoadFloorPlanDetailAsync(connection, id);
                if (detail != null)
                    results.Add(detail);
            }

            return results;
        }

        private static async Task<FloorPlanDetailDto?> LoadFloorPlanDetailAsync(SqliteConnection connection, string floorPlanId)
        {
            var floorPlanSql = @"
                SELECT floorPlanId, floorName, floorNumber, isActive, 
                       createdDate, modifiedDate
                FROM FloorPlans 
                WHERE floorPlanId = @floorPlanId";

            var floorPlan = await connection.QueryFirstOrDefaultAsync<FloorPlanDetailDto>(floorPlanSql, new { floorPlanId });

            if (floorPlan == null)
                return null;

            // CAST to REAL to ensure proper double conversion from SQLite
            var elementsSql = @"
                SELECT 
                    fpe.floorPlanElementId,
                    fpe.floorPlanId,
                    fpe.elementId,
                    fpe.tableId,
                    fpe.elementType,
                    CAST(fpe.xPosition AS REAL) as xPosition,
                    CAST(fpe.yPosition AS REAL) as yPosition,
                    CAST(fpe.width AS REAL) as width,
                    CAST(fpe.height AS REAL) as height,
                    CAST(fpe.rotation AS REAL) as rotation,
                    fpe.zIndex,
                    fpe.customColor,
                    fpe.customLabel,
                    fpe.isLocked,
                    fpe.createdDate,
                    fpe.modifiedDate,
                    t.tableId as TableId,
                    t.tableName,
                    t.tableNumber,
                    t.capacity,
                    t.status as Status,
                    t.size as Size,
                    t.shape as Shape
                FROM FloorPlanElements fpe
                LEFT JOIN Tables t ON fpe.tableId = t.tableId AND t.isActive = 1
                WHERE fpe.floorPlanId = @floorPlanId
                ORDER BY fpe.zIndex, fpe.createdDate";

            var elements = await connection.QueryAsync<FloorPlanElementDto, FloorPlanTableInfoDto?, FloorPlanElementDto>(
                elementsSql,
                (element, tableInfo) =>
                {
                    element.TableInfo = tableInfo;
                    return element;
                },
                new { floorPlanId },
                splitOn: "TableId"
            );

            floorPlan.Elements = elements.ToList();

            if (floorPlan.Elements.Any())
            {
                var maxX = floorPlan.Elements.Max(e => e.XPosition + e.Width);
                var maxY = floorPlan.Elements.Max(e => e.YPosition + e.Height);
                floorPlan.CanvasWidth = Math.Max(1200, maxX + 50);
                floorPlan.CanvasHeight = Math.Max(800, maxY + 50);
            }
            else
            {
                floorPlan.CanvasWidth = 1200;
                floorPlan.CanvasHeight = 800;
            }

            floorPlan.GridSpacing = 50;
            return floorPlan;
        }

        #endregion
    }
}
