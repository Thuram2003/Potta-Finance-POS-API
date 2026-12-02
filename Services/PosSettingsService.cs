using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Data.Sqlite;
using PottaAPI.Models;
using PottaAPI.Services.Interfaces;

namespace PottaAPI.Services
{
    public class PosSettingsService : IPosSettingsService
    {
        private readonly string _connectionString;

        public PosSettingsService(IConnectionStringProvider connectionStringProvider)
        {
            _connectionString = connectionStringProvider.GetConnectionString();
        }

        public async Task<PosSettingsDto> GetPosSettingsAsync()
        {
            try
            {
                using var connection = new SqliteConnection(_connectionString);
                await connection.OpenAsync();

                var columns = (await connection.QueryAsync<string>(
                    "SELECT name FROM pragma_table_info('Profile')")).ToHashSet(StringComparer.OrdinalIgnoreCase);

                var hasSeatCol = columns.Contains("enableSeatSelection");
                var sql = hasSeatCol
                    ? @"SELECT operationMode, tableSelectionMode, restaurantMode, enableSeatSelection
                        FROM Profile ORDER BY id DESC LIMIT 1"
                    : @"SELECT operationMode, tableSelectionMode, restaurantMode
                        FROM Profile ORDER BY id DESC LIMIT 1";

                var row = await connection.QueryFirstOrDefaultAsync(sql);
                if (row == null)
                    return new PosSettingsDto();

                return new PosSettingsDto
                {
                    OperationMode = (string?)row.operationMode ?? "standard",
                    TableSelectionMode = (string?)row.tableSelectionMode ?? "floorplan",
                    RestaurantMode = row.restaurantMode != null && Convert.ToBoolean(row.restaurantMode),
                    EnableSeatSelection = !hasSeatCol
                        || row.enableSeatSelection == null
                        || Convert.ToBoolean(row.enableSeatSelection)
                };
            }
            catch (Exception)
            {
                return new PosSettingsDto();
            }
        }

        public async Task<bool> GetEnableSeatSelectionAsync()
        {
            var settings = await GetPosSettingsAsync();
            return settings.EnableSeatSelection;
        }
    }
}
