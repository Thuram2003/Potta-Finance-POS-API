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
    // Table service for mobile operations (read-only list + status updates)
    public class TableService : ITableService
    {
        private static readonly HashSet<string> ValidStatuses = new(StringComparer.OrdinalIgnoreCase)
        {
            "Available",
            "Occupied",
            "Reserved",
            "Not Available"
        };

        private readonly string _connectionString;
        private readonly IPosSettingsService _posSettingsService;

        public TableService(IConnectionStringProvider connectionStringProvider, IPosSettingsService posSettingsService)
        {
            _connectionString = connectionStringProvider.GetConnectionString();
            _posSettingsService = posSettingsService;
        }

        #region Core Table Operations

        public async Task<List<TableDTO>> GetAllTablesAsync()
        {
            using var connection = new SqliteConnection(_connectionString);

            var sql = @"
                SELECT branchId, orgId, tableId, tableName, tableNumber, capacity, status, 
                       currentCustomerId, currentTransactionId, description, size, shape, reservationDate,
                       isActive, createdDate, modifiedDate, createdBy, updatedBy, isSynced, lastSynced
                FROM Tables 
                WHERE isActive = 1 
                ORDER BY tableNumber";

            var tables = (await connection.QueryAsync<TableDTO>(sql)).ToList();
            await AttachSeatSummariesAsync(connection, tables);
            return tables;
        }

        public async Task<List<TableDTO>> GetAvailableTablesAsync()
        {
            using var connection = new SqliteConnection(_connectionString);

            var sql = @"
                SELECT branchId, orgId, tableId, tableName, tableNumber, capacity, status, 
                       currentCustomerId, currentTransactionId, description, size, shape, reservationDate,
                       isActive, createdDate, modifiedDate, createdBy, updatedBy, isSynced, lastSynced
                FROM Tables 
                WHERE isActive = 1 AND status = 'Available'
                ORDER BY tableNumber";

            var tables = (await connection.QueryAsync<TableDTO>(sql)).ToList();
            await AttachSeatSummariesAsync(connection, tables);
            return tables;
        }

        public async Task<TableDTO?> GetTableByIdAsync(string tableId)
        {
            using var connection = new SqliteConnection(_connectionString);

            var sql = @"
                SELECT branchId, orgId, tableId, tableName, tableNumber, capacity, status, 
                       currentCustomerId, currentTransactionId, description, size, shape, reservationDate,
                       isActive, createdDate, modifiedDate, createdBy, updatedBy, isSynced, lastSynced
                FROM Tables 
                WHERE tableId = @tableId";

            var table = await connection.QueryFirstOrDefaultAsync<TableDTO>(sql, new { tableId });
            if (table != null)
            {
                await AttachSeatSummariesAsync(connection, new List<TableDTO> { table });
            }

            return table;
        }

        public async Task<bool> UpdateTableStatusAsync(string tableId, UpdateTableStatusDTO statusDto)
        {
            using var connection = new SqliteConnection(_connectionString);

            var normalized = NormalizeStatus(statusDto.Status);
            if (normalized == null)
                return false;

            var seatsEnabled = await _posSettingsService.GetEnableSeatSelectionAsync();

            // When seats are enabled and seats exist, Occupied only if every seat is occupied.
            // Partial occupancy stays Available so remaining seats can still be used.
            // When seats are disabled (table-only mode), honor Occupied directly.
            if (seatsEnabled && normalized == "Occupied")
            {
                var seatCheckSql = @"
                    SELECT 
                        COUNT(*) as totalSeats,
                        SUM(CASE WHEN status = 'Occupied' THEN 1 ELSE 0 END) as occupiedSeats
                    FROM Seats
                    WHERE tableId = @tableId AND isActive = 1";

                var result = await connection.QueryFirstOrDefaultAsync<(long TotalSeats, long? OccupiedSeats)>(
                    seatCheckSql, new { tableId });

                var total = (int)result.TotalSeats;
                var occupied = (int)(result.OccupiedSeats ?? 0);

                if (total > 0 && total != occupied)
                {
                    normalized = "Available";
                }
            }

            var sql = @"
                UPDATE Tables SET
                    status = @status,
                    currentCustomerId = @customerId,
                    currentTransactionId = @transactionId,
                    modifiedDate = @modifiedDate,
                    isSynced = 0
                WHERE tableId = @tableId AND isActive = 1";

            var rowsAffected = await connection.ExecuteAsync(sql, new
            {
                status = normalized,
                customerId = statusDto.CustomerId,
                transactionId = statusDto.TransactionId,
                modifiedDate = DateTime.UtcNow,
                tableId
            });

            return rowsAffected > 0;
        }

        #endregion

        #region Seat Operations

        public async Task<List<SeatDTO>> GetTableSeatsAsync(string tableId)
        {
            using var connection = new SqliteConnection(_connectionString);

            var sql = @"
                SELECT seatId, tableId, seatNumber, status, customerId, isActive,
                       createdDate, modifiedDate, createdBy, updatedBy, isSynced, lastSynced
                FROM Seats 
                WHERE tableId = @tableId AND isActive = 1 
                ORDER BY seatNumber";

            var seats = await connection.QueryAsync<SeatDTO>(sql, new { tableId });
            return seats.ToList();
        }

        public async Task<bool> UpdateSeatStatusAsync(string seatId, UpdateSeatStatusDTO statusDto)
        {
            using var connection = new SqliteConnection(_connectionString);

            var normalized = NormalizeStatus(statusDto.Status);
            if (normalized == null)
                return false;

            // Resolve tableId first
            var tableId = await connection.ExecuteScalarAsync<string?>(
                "SELECT tableId FROM Seats WHERE seatId = @seatId AND isActive = 1",
                new { seatId });

            if (string.IsNullOrEmpty(tableId))
                return false;

            var sql = @"
                UPDATE Seats SET
                    status = @status,
                    customerId = @customerId,
                    modifiedDate = @modifiedDate,
                    isSynced = 0
                WHERE seatId = @seatId AND isActive = 1";

            var rowsAffected = await connection.ExecuteAsync(sql, new
            {
                seatId,
                status = normalized,
                customerId = statusDto.CustomerId,
                modifiedDate = DateTime.UtcNow
            });

            if (rowsAffected <= 0)
                return false;

            // Keep parent table status in sync with seat occupancy when seat selection is on
            var seatsEnabled = await _posSettingsService.GetEnableSeatSelectionAsync();
            if (seatsEnabled)
            {
                await SyncTableStatusFromSeatsAsync(connection, tableId);
            }

            return true;
        }

        public async Task<bool> AreAllSeatsOccupiedAsync(string tableId)
        {
            using var connection = new SqliteConnection(_connectionString);

            var sql = @"
                SELECT COUNT(*) as TotalSeats,
                       SUM(CASE WHEN status = 'Occupied' THEN 1 ELSE 0 END) as OccupiedSeats
                FROM Seats
                WHERE tableId = @tableId AND isActive = 1";

            var result = await connection.QueryFirstOrDefaultAsync<(long TotalSeats, long? OccupiedSeats)>(sql, new { tableId });
            var total = (int)result.TotalSeats;
            var occupied = (int)(result.OccupiedSeats ?? 0);
            return total > 0 && total == occupied;
        }

        public async Task<bool> AnySeatsOccupiedAsync(string tableId)
        {
            using var connection = new SqliteConnection(_connectionString);

            var sql = @"
                SELECT COUNT(*)
                FROM Seats
                WHERE tableId = @tableId AND isActive = 1 AND status = 'Occupied'";

            var count = await connection.ExecuteScalarAsync<int>(sql, new { tableId });
            return count > 0;
        }

        #endregion

        #region Helpers

        private static string? NormalizeStatus(string? status)
        {
            if (string.IsNullOrWhiteSpace(status))
                return null;

            foreach (var valid in ValidStatuses)
            {
                if (string.Equals(valid, status.Trim(), StringComparison.OrdinalIgnoreCase))
                    return valid;
            }

            return null;
        }

        private static async Task AttachSeatSummariesAsync(SqliteConnection connection, List<TableDTO> tables)
        {
            if (tables.Count == 0)
                return;

            var seatSummarySql = @"
                SELECT 
                    tableId,
                    COUNT(*) as TotalSeats,
                    SUM(CASE WHEN status = 'Occupied' THEN 1 ELSE 0 END) as OccupiedSeats,
                    SUM(CASE WHEN status = 'Available' THEN 1 ELSE 0 END) as AvailableSeats,
                    SUM(CASE WHEN status = 'Reserved' THEN 1 ELSE 0 END) as ReservedSeats
                FROM Seats
                WHERE isActive = 1
                GROUP BY tableId";

            var summaries = (await connection.QueryAsync(seatSummarySql))
                .ToDictionary(
                    r => (string)r.tableId,
                    r => new TableSeatSummary
                    {
                        TotalSeats = (int)r.TotalSeats,
                        OccupiedSeats = (int)(r.OccupiedSeats ?? 0),
                        AvailableSeats = (int)(r.AvailableSeats ?? 0),
                        ReservedSeats = (int)(r.ReservedSeats ?? 0)
                    });

            foreach (var table in tables)
            {
                if (summaries.TryGetValue(table.TableId, out var summary))
                    table.SeatSummary = summary;
                else
                    table.SeatSummary = new TableSeatSummary();
            }
        }

        /// <summary>
        /// Mirrors desktop UpdateTableStatusBasedOnTransactions seat rules:
        /// all occupied → Occupied; any/none → Available (partial stays bookable).
        /// Does not override Reserved / Not Available tables.
        /// </summary>
        private static async Task SyncTableStatusFromSeatsAsync(SqliteConnection connection, string tableId)
        {
            var currentStatus = await connection.ExecuteScalarAsync<string?>(
                "SELECT status FROM Tables WHERE tableId = @tableId AND isActive = 1",
                new { tableId });

            if (string.IsNullOrEmpty(currentStatus))
                return;

            // Manual hold states should not be overwritten by seat changes
            if (string.Equals(currentStatus, "Reserved", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(currentStatus, "Not Available", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var seatSql = @"
                SELECT COUNT(*) as TotalSeats,
                       SUM(CASE WHEN status = 'Occupied' THEN 1 ELSE 0 END) as OccupiedSeats
                FROM Seats
                WHERE tableId = @tableId AND isActive = 1";

            var result = await connection.QueryFirstOrDefaultAsync<(long TotalSeats, long? OccupiedSeats)>(
                seatSql, new { tableId });

            var total = (int)result.TotalSeats;
            var occupied = (int)(result.OccupiedSeats ?? 0);

            string newStatus;
            if (total > 0 && total == occupied)
                newStatus = "Occupied";
            else
                newStatus = "Available";

            if (string.Equals(currentStatus, newStatus, StringComparison.OrdinalIgnoreCase))
                return;

            await connection.ExecuteAsync(@"
                UPDATE Tables SET
                    status = @status,
                    modifiedDate = @modifiedDate,
                    isSynced = 0
                WHERE tableId = @tableId AND isActive = 1",
                new
                {
                    status = newStatus,
                    modifiedDate = DateTime.UtcNow,
                    tableId
                });
        }

        #endregion
    }
}
