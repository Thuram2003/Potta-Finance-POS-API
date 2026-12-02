using Dapper;
using Microsoft.Data.Sqlite;
using PottaAPI.Models;
using PottaAPI.Services.Interfaces;
using System.Collections.Generic;
using System.Text.Json;

namespace PottaAPI.Services
{
    public class OrderService : IOrderService
    {
        private readonly string _connectionString;
        private readonly ITaxService? _taxService;

        public OrderService(IConnectionStringProvider connectionStringProvider, ITaxService? taxService = null)
        {
            _connectionString = connectionStringProvider.GetConnectionString();
            _taxService = taxService;
        }

        public async Task<string> CreateWaitingTransactionAsync(CreateWaitingTransactionDto transaction)
        {
            try
            {
                if (transaction.StaffId <= 0)
                {
                    transaction.StaffId = 1;
                }

                if (_taxService != null)
                {
                    await _taxService.UpdateOrderItemTaxesAsync(transaction.Items);
                    Console.WriteLine($"✅ Taxes calculated for {transaction.Items.Count} items");
                }

                var transactionId = "M" + DateTime.Now.ToString("yyyyMMddHHmmss") + new Random().Next(1000, 9999);

                var sql = @"
                    INSERT INTO WaitingTransactions (
                        TransactionId, CartItems, CustomerId, TableId, TableNumber, 
                        TableName, SeatIds, StaffId, Notes, CreatedDate, ModifiedDate, Status,
                        IsRefired, RefireReason, RefiredAt, RefiredByStaffId, RefiredByStaffName, RefiredItemIndices,
                        createdBy, updatedBy
                    ) 
                    VALUES (
                        @TransactionId, @CartItems, @CustomerId, @TableId, @TableNumber, 
                        @TableName, @SeatIds, @StaffId, @Notes, @CreatedDate, @ModifiedDate, @Status,
                        @IsRefired, @RefireReason, @RefiredAt, @RefiredByStaffId, @RefiredByStaffName, @RefiredItemIndices,
                        @createdBy, @updatedBy
                    )";

                var jsonOptions = new JsonSerializerOptions
                {
                    WriteIndented = false,
                    PropertyNamingPolicy = null
                };
                
                var cartItemsJson = JsonSerializer.Serialize(transaction.Items, jsonOptions);
                var auditUser = $"Staff_{transaction.StaffId}";

                using var connection = new SqliteConnection(_connectionString);
                await connection.OpenAsync();
                using var dbTransaction = connection.BeginTransaction();

                try
                {
                    int result = await connection.ExecuteAsync(sql, new
                    {
                        TransactionId = transactionId,
                        CartItems = cartItemsJson,
                        CustomerId = string.IsNullOrWhiteSpace(transaction.CustomerId) ? DBNull.Value : (object)transaction.CustomerId,
                        TableId = string.IsNullOrWhiteSpace(transaction.TableId) ? DBNull.Value : (object)transaction.TableId,
                        TableNumber = transaction.TableNumber.HasValue ? (object)transaction.TableNumber.Value : DBNull.Value,
                        TableName = string.IsNullOrWhiteSpace(transaction.TableName) ? DBNull.Value : (object)transaction.TableName,
                        SeatIds = string.IsNullOrWhiteSpace(transaction.SeatIds) ? DBNull.Value : (object)transaction.SeatIds,
                        StaffId = transaction.StaffId <= 0 ? 1 : transaction.StaffId,
                        Notes = string.IsNullOrWhiteSpace(transaction.Notes) ? DBNull.Value : (object)transaction.Notes,
                        CreatedDate = DateTime.Now,
                        ModifiedDate = DateTime.Now,
                        Status = "Pending",
                        IsRefired = false,
                        RefireReason = (object?)null ?? DBNull.Value,
                        RefiredAt = (object?)null ?? DBNull.Value,
                        RefiredByStaffId = (object?)null ?? DBNull.Value,
                        RefiredByStaffName = (object?)null ?? DBNull.Value,
                        RefiredItemIndices = (object?)null ?? DBNull.Value,
                        createdBy = auditUser,
                        updatedBy = auditUser
                    }, dbTransaction);

                    // Auto-update seat statuses if seatIds were provided.
                    // This means the mobile only needs to call POST /api/orders 
                    // no separate seat status calls required.
                    if (!string.IsNullOrEmpty(transaction.SeatIds))
                    {
                        var seatIdList = transaction.SeatIds
                            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

                        if (seatIdList.Length > 0)
                        {
                            await connection.ExecuteAsync(@"
                                UPDATE Seats 
                                SET status = 'Occupied', modifiedDate = @modifiedDate
                                WHERE seatId IN @seatIds",
                                new { seatIds = seatIdList, modifiedDate = DateTime.UtcNow },
                                dbTransaction);

                            Console.WriteLine($"✅ Auto-marked {seatIdList.Length} seat(s) as Occupied for order {transactionId}");
                        }
                    }

                    // Sync table status after seat/order changes
                    if (!string.IsNullOrEmpty(transaction.TableId))
                    {
                        await SyncTableStatusFromSeatsAndOrdersAsync(connection, transaction.TableId, dbTransaction);
                        Console.WriteLine($"✅ Synced table status for table {transaction.TableId}");
                    }

                    dbTransaction.Commit();
                    Console.WriteLine($"✅ Waiting transaction created (ID: {transactionId}). Rows affected: {result}");
                    return transactionId;
                }
                catch
                {
                    dbTransaction.Rollback();
                    throw;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"❌ Error creating waiting transaction: {ex.Message}");
                throw new Exception($"Failed to create waiting transaction: {ex.Message}");
            }
        }

        public async Task<List<WaitingTransactionDto>> GetWaitingTransactionsAsync(int? staffId = null)
        {
            var transactions = new List<WaitingTransactionDto>();
            try
            {
                var sql = @"
                    SELECT TransactionId, CartItems, CustomerId, TableId, TableNumber, 
                           TableName, SeatIds, StaffId, Status, Notes, CreatedDate, ModifiedDate,
                           IsRefired, RefireReason, RefiredAt, RefiredByStaffId, RefiredByStaffName, RefiredItemIndices
                    FROM WaitingTransactions";

                if (staffId.HasValue)
                {
                    sql += " WHERE StaffId = @StaffId";
                }

                sql += " ORDER BY IsRefired DESC, CreatedDate ASC";

                using var connection = new SqliteConnection(_connectionString);
                await connection.OpenAsync();
                
                var results = await connection.QueryAsync<dynamic>(sql, staffId.HasValue ? new { StaffId = staffId.Value } : null);

                foreach (var row in results)
                {
                    try
                    {
                        var itemsJson = (string)row.CartItems ?? "[]";
                        
                        var jsonOptions = new JsonSerializerOptions
                        {
                            PropertyNamingPolicy = null
                        };
                        
                        var items = JsonSerializer.Deserialize<List<WaitingTransactionItemDto>>(itemsJson, jsonOptions) 
                            ?? new List<WaitingTransactionItemDto>();

                        if (_taxService != null && items.Count > 0)
                        {
                            await _taxService.UpdateOrderItemTaxesAsync(items);
                        }

                        var transaction = new WaitingTransactionDto
                        {
                            TransactionId = (string)row.TransactionId ?? "",
                            CustomerId = row.CustomerId != null ? (string)row.CustomerId : null,
                            TableId = row.TableId != null ? (string)row.TableId : null,
                            TableNumber = row.TableNumber != null ? (int?)row.TableNumber : null,
                            TableName = row.TableName != null ? (string)row.TableName : null,
                            SeatIds = row.SeatIds != null ? (string)row.SeatIds : null,
                            StaffId = row.StaffId != null ? (int?)row.StaffId : null,
                            Status = (string)row.Status ?? "Pending",
                            Notes = row.Notes != null ? (string)row.Notes : null,
                            CreatedDate = DateTime.Parse(row.CreatedDate),
                            ModifiedDate = DateTime.Parse(row.ModifiedDate),
                            Items = items,
                            // Refire properties
                            IsRefired = row.IsRefired != null && Convert.ToBoolean(row.IsRefired),
                            RefireReason = row.RefireReason != null ? (string)row.RefireReason : null,
                            RefiredAt = row.RefiredAt != null ? DateTime.Parse(row.RefiredAt) : null,
                            RefiredByStaffId = row.RefiredByStaffId != null ? (int?)row.RefiredByStaffId : null,
                            RefiredByStaffName = row.RefiredByStaffName != null ? (string)row.RefiredByStaffName : null,
                            RefiredItemIndices = row.RefiredItemIndices != null ? (string)row.RefiredItemIndices : null
                        };

                        if (!string.IsNullOrEmpty(transaction.TransactionId))
                        {
                            // Strictly filter: do not return online orders older than 24 hours
                            bool isOnline = (row.IsOnlineOrder != null && Convert.ToBoolean(row.IsOnlineOrder)) ||
                                            transaction.TransactionId.StartsWith("web_", StringComparison.OrdinalIgnoreCase) ||
                                            (!string.IsNullOrEmpty(transaction.TableName) && transaction.TableName.IndexOf("Online", StringComparison.OrdinalIgnoreCase) >= 0);

                            if (isOnline)
                            {
                                var utcCreated = transaction.CreatedDate.Kind == DateTimeKind.Utc ? transaction.CreatedDate : transaction.CreatedDate.ToUniversalTime();
                                if ((DateTime.UtcNow - utcCreated).TotalHours > 24)
                                {
                                    continue; // Skip online order older than 24 hours
                                }
                            }

                            transactions.Add(transaction);
                        }
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"⚠️ Error parsing transaction row: {ex.Message}");
                    }
                }

                // Also merge active online orders from OnlineOrders table that might not be in WaitingTransactions
                try
                {
                    var existingTxIds = new HashSet<string>(transactions.Select(t => t.TransactionId), StringComparer.OrdinalIgnoreCase);
                    var onlineOrders = await GetOnlineOrdersAsync();
                    foreach (var o in onlineOrders)
                    {
                        if (o == null) continue;
                        string webTxId = $"web_{o.OrderNumber}";
                        if (!existingTxIds.Contains(o.OrderNumber) && !existingTxIds.Contains(o.CloudId) && !existingTxIds.Contains(webTxId))
                        {

                            DateTime orderDate = string.IsNullOrEmpty(o.UpdatedAt) ? DateTime.Now : (DateTime.TryParse(o.UpdatedAt, out var parsedDt) ? parsedDt : DateTime.Now);
                            var utcOrder = orderDate.Kind == DateTimeKind.Utc ? orderDate : orderDate.ToUniversalTime();
                            if ((DateTime.UtcNow - utcOrder).TotalHours > 24)
                            {
                                continue; // Strictly skip online orders older than 24 hours
                            }

                            string tableName = o.IsDelivery ? "Online Delivery" : "Online Pickup";

                            var onlineTx = new WaitingTransactionDto
                            {
                                TransactionId = webTxId,
                                CustomerId = null,
                                CustomerName = !string.IsNullOrWhiteSpace(o.CustomerName) && !o.CustomerName.Equals("Online Customer", StringComparison.OrdinalIgnoreCase) ? o.CustomerName : "Online Customer",
                                CustomerPhone = null,
                                DeliveryAddress = o.IsDelivery && IsRealAddress(o.DeliveryAddress) ? o.DeliveryAddress : null,
                                IsOnlineOrder = true,
                                IsDelivery = o.IsDelivery,
                                TableName = tableName,
                                Status = o.Status,
                                Notes = null, 
                                CreatedDate = orderDate,
                                ModifiedDate = DateTime.Now,
                                Items = o.Items
                            };
                            transactions.Add(onlineTx);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"⚠️ Note on merging online orders into waiting: {ex.Message}");
                }

                Console.WriteLine($"✅ Retrieved {transactions.Count} waiting transactions");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"❌ Error getting waiting transactions: {ex.Message}");
                throw new Exception($"Failed to get waiting transactions: {ex.Message}");
            }

            return transactions;
        }

        public async Task<WaitingTransactionDto?> GetWaitingTransactionByIdAsync(string transactionId)
        {
            var sql = @"
        SELECT TransactionId, CartItems, CustomerId, TableId, TableNumber, 
               TableName, StaffId, Status, Notes, SeatIds, CreatedDate, ModifiedDate
        FROM WaitingTransactions
        WHERE TransactionId = @TransactionId";

            using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync();

            var row = await connection.QueryFirstOrDefaultAsync<WaitingTransactionRaw>(
                sql,
                new { TransactionId = transactionId });

            if (row == null) return null;

            var items = JsonSerializer.Deserialize<List<WaitingTransactionItemDto>>(
                row.CartItems ?? "[]",
                new JsonSerializerOptions { PropertyNamingPolicy = null }) ?? new();

            if (_taxService != null && items.Count > 0)
                await _taxService.UpdateOrderItemTaxesAsync(items);

            return new WaitingTransactionDto
            {
                TransactionId = row.TransactionId,
                CustomerId = row.CustomerId,
                TableId = row.TableId,
                TableNumber = row.TableNumber,
                TableName = row.TableName,
                StaffId = row.StaffId,
                Status = row.Status,
                Notes = row.Notes,
                SeatIds = row.SeatIds,
                CreatedDate = DateTime.Parse(row.CreatedDate),
                ModifiedDate = DateTime.Parse(row.ModifiedDate),
                Items = items
            };
        }

        public async Task<bool> UpdateWaitingTransactionStatusAsync(string transactionId, string status)
        {
            try
            {
                using var connection = new SqliteConnection(_connectionString);
                await connection.OpenAsync();

                // If status is "Completed", also mark all items as completed
                if (status == "Completed")
                {
                    // Get current transaction with items
                    var transaction = await GetWaitingTransactionByIdAsync(transactionId);
                    if (transaction != null && transaction.Items != null && transaction.Items.Count > 0)
                    {
                        // Mark all items as completed
                        foreach (var item in transaction.Items)
                        {
                            item.IsCompleted = true;
                        }

                        // Serialize updated items
                        var jsonOptions = new JsonSerializerOptions
                        {
                            WriteIndented = false,
                            PropertyNamingPolicy = null
                        };
                        var updatedCartItemsJson = JsonSerializer.Serialize(transaction.Items, jsonOptions);

                        // Update both status and cart items
                        var sql = @"
                            UPDATE WaitingTransactions 
                            SET Status = @Status, CartItems = @CartItems, ModifiedDate = @ModifiedDate 
                            WHERE TransactionId = @TransactionId";

                        int result = await connection.ExecuteAsync(sql, new
                        {
                            Status = status,
                            CartItems = updatedCartItemsJson,
                            ModifiedDate = DateTime.Now,
                            TransactionId = transactionId
                        });

                        Console.WriteLine($"✅ Transaction status updated to 'Completed' and all items marked as completed (ID: {transactionId}). Rows affected: {result}");
                        return result > 0;
                    }
                }

                // For other statuses, just update the status
                var simpleSql = @"
                    UPDATE WaitingTransactions 
                    SET Status = @Status, ModifiedDate = @ModifiedDate 
                    WHERE TransactionId = @TransactionId";

                int simpleResult = await connection.ExecuteAsync(simpleSql, new
                {
                    Status = status,
                    ModifiedDate = DateTime.Now,
                    TransactionId = transactionId
                });

                // Also sync status on matching OnlineOrders if present
                try
                {
                    var cleanNum = transactionId.StartsWith("web_", StringComparison.OrdinalIgnoreCase) 
                        ? transactionId.Substring(4) 
                        : transactionId;

                    await connection.ExecuteAsync(@"
                        UPDATE OnlineOrders 
                        SET order_status = @Status, updated_at = @UpdatedAt
                        WHERE order_number = @Num OR cloud_id = @Num OR order_number = @TxId OR cloud_id = @TxId",
                        new { Status = status, Num = cleanNum, TxId = transactionId, UpdatedAt = DateTime.UtcNow.ToString("o") });
                }
                catch { }

                Console.WriteLine($"✅ Transaction status updated to '{status}' (ID: {transactionId}). Rows affected: {simpleResult}");
                return simpleResult > 0;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"❌ Error updating transaction status: {ex.Message}");
                throw new Exception($"Failed to update transaction status: {ex.Message}");
            }
        }

        public async Task<bool> DeleteWaitingTransactionAsync(string transactionId)
        {
            using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync();
            using var transaction = connection.BeginTransaction();

            try
            {
                // Get table ID before deleting
                var tableId = await connection.QueryFirstOrDefaultAsync<string>(
                    "SELECT TableId FROM WaitingTransactions WHERE TransactionId = @id",
                    new { id = transactionId },
                    transaction);

                // Delete related records FIRST to avoid foreign key constraint errors
                // 1. Delete print bill requests
                await connection.ExecuteAsync(
                    "DELETE FROM PrintBillRequests WHERE transactionId = @id",
                    new { id = transactionId },
                    transaction);

                // 2. Delete pay entire bill requests
                await connection.ExecuteAsync(
                    "DELETE FROM PayEntireBillRequests WHERE transactionId = @id",
                    new { id = transactionId },
                    transaction);

                // 3. Delete tax adjustment audit logs
                await connection.ExecuteAsync(
                    "DELETE FROM TaxAdjustmentAuditLog WHERE transactionId = @id",
                    new { id = transactionId },
                    transaction);

                // 4. Now delete the waiting transaction itself
                var deleted = await connection.ExecuteAsync(
                    "DELETE FROM WaitingTransactions WHERE TransactionId = @id",
                    new { id = transactionId },
                    transaction);

                // Also mark matching OnlineOrders as COMPLETED if present
                try
                {
                    var cleanNum = transactionId.StartsWith("web_", StringComparison.OrdinalIgnoreCase) 
                        ? transactionId.Substring(4) 
                        : transactionId;

                    var onlineUpdated = await connection.ExecuteAsync(@"
                        UPDATE OnlineOrders 
                        SET status = 'COMPLETED', order_status = 'Completed', updated_at = @UpdatedAt
                        WHERE order_number = @Num OR cloud_id = @Num OR order_number = @TxId OR cloud_id = @TxId",
                        new { Num = cleanNum, TxId = transactionId, UpdatedAt = DateTime.UtcNow.ToString("o") },
                        transaction);

                    if (onlineUpdated > 0)
                    {
                        deleted = Math.Max(deleted, onlineUpdated);
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"⚠️ Note on online order completion sync: {ex.Message}");
                }

                // 5. Update table status if this was the last order on the table
                if (deleted > 0 && !string.IsNullOrEmpty(tableId))
                {
                    // Check remaining orders
                    var remaining = await connection.ExecuteScalarAsync<long>(
                        "SELECT COUNT(*) FROM WaitingTransactions WHERE TableId = @tableId",
                        new { tableId },
                        transaction);

                    if (remaining == 0)
                    {
                        // Free the table
                        await connection.ExecuteAsync(@"
                            UPDATE Tables 
                            SET status = 'Available', currentTransactionId = NULL, currentCustomerId = NULL
                            WHERE tableId = @tableId",
                            new { tableId }, transaction);

                        // Free all seats on the table
                        await connection.ExecuteAsync(@"
                            UPDATE Seats 
                            SET status = 'Available', customerId = NULL
                            WHERE tableId = @tableId",
                            new { tableId }, transaction);
                    }
                }

                transaction.Commit();
                return deleted > 0;
            }
            catch
            {
                transaction.Rollback();
                throw;
            }
        }

        public async Task<List<WaitingTransactionDto>> GetOrdersByTableAsync(string tableId)
            => await GetOrdersAsync("TableId", tableId);

        public async Task<List<WaitingTransactionDto>> GetOrdersByCustomerAsync(string customerId)
            => await GetOrdersAsync("CustomerId", customerId);

        private async Task<List<WaitingTransactionDto>> GetOrdersAsync(string columnName, string id)
        {
            var allowedColumns = new[] { "TableId", "CustomerId" };
            if (!allowedColumns.Contains(columnName)) throw new ArgumentException("Invalid column");

            var sql = $@"
        SELECT TransactionId, CartItems, CustomerId, TableId, TableNumber, 
               TableName, StaffId, Status, Notes, CreatedDate, ModifiedDate
        FROM WaitingTransactions
        WHERE {columnName} = @id
        ORDER BY CreatedDate DESC";

            using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync();

            var rows = await connection.QueryAsync<WaitingTransactionRaw>(sql, new { id });

            return rows.Select(row => new WaitingTransactionDto
            {
                TransactionId = row.TransactionId,
                CustomerId = row.CustomerId,
                TableId = row.TableId,
                TableNumber = row.TableNumber, 
                TableName = row.TableName,
                StaffId = row.StaffId,
                Status = row.Status,
                Notes = row.Notes,
                CreatedDate = DateTime.Parse(row.CreatedDate),
                ModifiedDate = DateTime.Parse(row.ModifiedDate),
                Items = JsonSerializer.Deserialize<List<WaitingTransactionItemDto>>(
                    row.CartItems ?? "[]",
                    new JsonSerializerOptions { PropertyNamingPolicy = null }) ?? new()
            }).ToList();
        }

        public async Task<bool> UpdateWaitingTransactionItemsAsync(string transactionId, List<WaitingTransactionItemDto> items, int? staffId = null)
        {
            try
            {
                // Recalculate taxes if tax service is available
                if (_taxService != null && items.Count > 0)
                {
                    await _taxService.UpdateOrderItemTaxesAsync(items);
                    Console.WriteLine($"✅ Taxes recalculated for {items.Count} items");
                }

                var jsonOptions = new JsonSerializerOptions
                {
                    WriteIndented = false,
                    PropertyNamingPolicy = null
                };

                var cartItemsJson = JsonSerializer.Serialize(items, jsonOptions);

                var sql = @"
            UPDATE WaitingTransactions 
            SET CartItems = @CartItems,
                ModifiedDate = @ModifiedDate
                " + (staffId.HasValue ? ", StaffId = @StaffId" : "") + @"
            WHERE TransactionId = @TransactionId";

                using var connection = new SqliteConnection(_connectionString);
                await connection.OpenAsync();

                int result = await connection.ExecuteAsync(sql, new
                {
                    CartItems = cartItemsJson,
                    ModifiedDate = DateTime.Now,
                    TransactionId = transactionId,
                    StaffId = staffId
                });

                Console.WriteLine($"✅ Transaction items updated (ID: {transactionId}). Rows affected: {result}");
                return result > 0;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"❌ Error updating transaction items: {ex.Message}");
                throw new Exception($"Failed to update transaction items: {ex.Message}");
            }
        }

        private static bool _onlineOrdersColumnChecked = false;
        private static async Task EnsureOnlineOrdersOrderStatusColumnAsync(SqliteConnection connection)
        {
            if (_onlineOrdersColumnChecked) return;
            try
            {
                var pragmaSql = "PRAGMA table_info(OnlineOrders);";
                var columns = await connection.QueryAsync<dynamic>(pragmaSql);
                bool hasCol = false;
                foreach (var col in columns)
                {
                    string name = (string)col.name;
                    if (string.Equals(name, "order_status", StringComparison.OrdinalIgnoreCase))
                    {
                        hasCol = true;
                        break;
                    }
                }
                if (!hasCol)
                {
                    await connection.ExecuteAsync("ALTER TABLE OnlineOrders ADD COLUMN order_status TEXT DEFAULT 'Pending';");
                }
                _onlineOrdersColumnChecked = true;
            }
            catch { }
        }

        public async Task<List<OnlineOrderDto>> GetOnlineOrdersAsync(string? status = null)
        {
            var orders = new List<OnlineOrderDto>();
            try
            {
                using var connection = new SqliteConnection(_connectionString);
                await connection.OpenAsync();
                await EnsureOnlineOrdersOrderStatusColumnAsync(connection);

                var sql = @"
                    SELECT cloud_id AS CloudId, order_number AS OrderNumber, status AS Status,
                           order_status AS OrderStatus,
                           payment_method AS PaymentMethod, amount AS Amount, raw_json AS RawJson,
                           stock_applied_at AS StockAppliedAt, stock_reversed_at AS StockReversedAt,
                           updated_at AS UpdatedAt
                    FROM OnlineOrders
                    WHERE order_status NOT IN ('Completed', 'Cancelled')
                      AND (datetime(updated_at) >= datetime('now', '-24 hours') OR updated_at >= datetime('now', '-24 hours'))";

                if (!string.IsNullOrEmpty(status))
                {
                    sql += " AND (status = @Status OR order_status = @Status)";
                }

                sql += " ORDER BY updated_at DESC";

                var results = await connection.QueryAsync<dynamic>(sql, !string.IsNullOrEmpty(status) ? new { Status = status } : null);

                foreach (var row in results)
                {
                    try
                    {
                        var dto = ParseOnlineOrderRow(row);
                        if (dto != null)
                        {
                            // Strictly do not return online orders older than 24 hours
                            DateTime? orderDt = null;
                            DateTime parsedUp = default;
                            DateTime parsedCr = default;
                            if (!string.IsNullOrEmpty(dto.UpdatedAt) && DateTime.TryParse(dto.UpdatedAt, out parsedUp))
                                orderDt = parsedUp;
                            else if (!string.IsNullOrEmpty(dto.CreatedAt) && DateTime.TryParse(dto.CreatedAt, out parsedCr))
                                orderDt = parsedCr;

                            if (orderDt.HasValue)
                            {
                                var utc = orderDt.Value.Kind == DateTimeKind.Utc ? orderDt.Value : orderDt.Value.ToUniversalTime();
                                if ((DateTime.UtcNow - utc).TotalHours > 24)
                                {
                                    continue;
                                }
                            }

                            orders.Add(dto);
                        }
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"⚠️ Error parsing online order row: {ex.Message}");
                    }
                }

                Console.WriteLine($"✅ Retrieved {orders.Count} online orders from OnlineOrders table");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"❌ Error getting online orders: {ex.Message}");
            }
            return orders;
        }

        public async Task<OnlineOrderDto?> GetOnlineOrderByIdAsync(string idOrOrderNumber)
        {
            try
            {
                using var connection = new SqliteConnection(_connectionString);
                await connection.OpenAsync();
                await EnsureOnlineOrdersOrderStatusColumnAsync(connection);

                var sql = @"
                    SELECT cloud_id AS CloudId, order_number AS OrderNumber, status AS Status,
                           order_status AS OrderStatus,
                           payment_method AS PaymentMethod, amount AS Amount, raw_json AS RawJson,
                           stock_applied_at AS StockAppliedAt, stock_reversed_at AS StockReversedAt,
                           updated_at AS UpdatedAt
                    FROM OnlineOrders
                    WHERE cloud_id = @Id OR order_number = @Id
                    LIMIT 1";

                var row = await connection.QueryFirstOrDefaultAsync<dynamic>(sql, new { Id = idOrOrderNumber });
                if (row != null)
                {
                    return ParseOnlineOrderRow(row);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"❌ Error getting online order by ID: {ex.Message}");
            }
            return null;
        }

        public async Task<bool> UpdateOnlineOrderStatusAsync(string idOrOrderNumber, string status, string? paymentMethod = null, string? note = null, string? orderStatus = null)
        {
            try
            {
                if (string.IsNullOrEmpty(orderStatus))
                {
                    var u = status.ToUpperInvariant();
                    if (u == "READY") orderStatus = "Ready";
                    else if (u == "DELAYED") orderStatus = "Delayed";
                    else if (u == "COMPLETED" || u == "FULFILLED" || u == "DELIVERED") orderStatus = "Completed";
                    else if (u == "CANCELLED" || u == "REJECTED") orderStatus = "Cancelled";
                }

                var sql = @"
                    UPDATE OnlineOrders 
                    SET status = @Status, 
                        updated_at = @UpdatedAt" +
                        (!string.IsNullOrEmpty(orderStatus) ? ", order_status = @OrderStatus" : "") +
                        (!string.IsNullOrEmpty(paymentMethod) ? ", payment_method = @PaymentMethod" : "") + @"
                    WHERE cloud_id = @Id OR order_number = @Id";

                using var connection = new SqliteConnection(_connectionString);
                await connection.OpenAsync();
                await EnsureOnlineOrdersOrderStatusColumnAsync(connection);

                int result = await connection.ExecuteAsync(sql, new
                {
                    Status = status,
                    OrderStatus = orderStatus,
                    UpdatedAt = DateTime.UtcNow.ToString("o"),
                    PaymentMethod = paymentMethod,
                    Id = idOrOrderNumber
                });

                // Also sync status on matching waiting transaction if present
                try
                {
                    var updateWaitingSql = @"
                        UPDATE WaitingTransactions
                        SET Status = @Status, ModifiedDate = @ModifiedDate
                        WHERE TransactionId = @TxId OR TransactionId = @WebTxId";

                    await connection.ExecuteAsync(updateWaitingSql, new
                    {
                        Status = !string.IsNullOrEmpty(orderStatus) ? orderStatus : status,
                        ModifiedDate = DateTime.Now.ToString("o"),
                        TxId = idOrOrderNumber,
                        WebTxId = $"web_{idOrOrderNumber}"
                    });
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"⚠️ Note on waiting transaction status sync: {ex.Message}");
                }

                Console.WriteLine($"✅ Online order {idOrOrderNumber} status updated to {status} (orderStatus: {orderStatus})");
                return result > 0;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"❌ Error updating online order status: {ex.Message}");
                return false;
            }
        }

        private OnlineOrderDto ParseOnlineOrderRow(dynamic row)
        {
            var rawStatus = (string)row.Status ?? "PENDING";
            var rawOrderStatus = row.OrderStatus != null ? (string)row.OrderStatus : null;

            string orderStatus = "Pending";
            if (!string.IsNullOrEmpty(rawOrderStatus))
            {
                var u = rawOrderStatus.ToUpperInvariant();
                if (u == "READY") orderStatus = "Ready";
                else if (u == "DELAYED") orderStatus = "Delayed";
                else if (u == "COMPLETED" || u == "DELIVERED" || u == "FULFILLED") orderStatus = "Completed";
                else if (u == "CANCELLED" || u == "REJECTED") orderStatus = "Cancelled";
                else orderStatus = "Pending";
            }
            else
            {
                var u = rawStatus.ToUpperInvariant();
                if (u == "READY") orderStatus = "Ready";
                else if (u == "DELAYED") orderStatus = "Delayed";
                else if (u == "COMPLETED" || u == "DELIVERED" || u == "FULFILLED") orderStatus = "Completed";
                else if (u == "CANCELLED" || u == "REJECTED") orderStatus = "Cancelled";
                else orderStatus = "Pending";
            }

            var dto = new OnlineOrderDto
            {
                CloudId = (string)row.CloudId ?? "",
                OrderNumber = (string)row.OrderNumber ?? "",
                Status = rawStatus,
                OrderStatus = orderStatus,
                PaymentMethod = row.PaymentMethod != null ? (string)row.PaymentMethod : null,
                Amount = row.Amount != null ? Convert.ToDecimal(row.Amount) : null,
                RawJson = (string)row.RawJson ?? "{}",
                StockAppliedAt = row.StockAppliedAt != null ? (string)row.StockAppliedAt : null,
                StockReversedAt = row.StockReversedAt != null ? (string)row.StockReversedAt : null,
                UpdatedAt = (string)row.UpdatedAt ?? ""
            };

            dto.IsPaid = dto.Status.Equals("PAID", StringComparison.OrdinalIgnoreCase) ||
                         (dto.PaymentMethod != null && dto.PaymentMethod.IndexOf("SUCCESS", StringComparison.OrdinalIgnoreCase) >= 0);

            // Parse RawJson for enriched details (customer, address, items)
            try
            {
                using var doc = JsonDocument.Parse(dto.RawJson);
                var root = doc.RootElement;

                // 1. Customer info (Flat + Nested objects)
                string customerId = null;
                if (root.TryGetProperty("customer_id", out var cid) && cid.ValueKind == JsonValueKind.String) customerId = cid.GetString();
                if (string.IsNullOrEmpty(customerId) && root.TryGetProperty("customerId", out var cid2) && cid2.ValueKind == JsonValueKind.String) customerId = cid2.GetString();
                if (string.IsNullOrEmpty(customerId) && root.TryGetProperty("user_id", out var uid) && uid.ValueKind == JsonValueKind.String) customerId = uid.GetString();
                if (string.IsNullOrEmpty(customerId) && root.TryGetProperty("userId", out var uid2) && uid2.ValueKind == JsonValueKind.String) customerId = uid2.GetString();
                if (string.IsNullOrEmpty(customerId) && root.TryGetProperty("client_id", out var clid) && clid.ValueKind == JsonValueKind.String) customerId = clid.GetString();

                string[] nameKeys = { "customer_name", "customerName", "name", "full_name", "fullName", "client_name", "recipient_name", "receiver_name", "contact_name" };
                foreach (var k in nameKeys)
                {
                    if (root.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()) && !v.GetString().Equals("Online Customer", StringComparison.OrdinalIgnoreCase))
                    {
                        dto.CustomerName = v.GetString().Trim();
                        break;
                    }
                }

                string[] phoneKeys = { "customer_phone", "customerPhone", "phone", "phone_number", "phoneNumber", "tel", "mobile", "recipient_phone", "receiver_phone", "contact_phone" };
                foreach (var k in phoneKeys)
                {
                    if (root.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()))
                    {
                        dto.CustomerPhone = v.GetString().Trim();
                        break;
                    }
                }

                string[] objKeys = { "customerData", "customer_data", "customer", "user", "client", "buyer", "contact", "recipient", "shipping_address", "delivery_info", "delivery_address", "metadata" };
                foreach (var ok in objKeys)
                {
                    if (root.TryGetProperty(ok, out var objElem) && objElem.ValueKind == JsonValueKind.Object)
                    {
                        if (string.IsNullOrEmpty(customerId) && objElem.TryGetProperty("id", out var idElem) && idElem.ValueKind == JsonValueKind.String) customerId = idElem.GetString();
                        if (string.IsNullOrEmpty(customerId) && objElem.TryGetProperty("customer_id", out var idElem2) && idElem2.ValueKind == JsonValueKind.String) customerId = idElem2.GetString();

                        if (string.IsNullOrEmpty(dto.CustomerName) && objElem.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String && !n.GetString().Equals("Online Customer", StringComparison.OrdinalIgnoreCase)) dto.CustomerName = n.GetString();
                        if (string.IsNullOrEmpty(dto.CustomerName) && objElem.TryGetProperty("full_name", out var fn) && fn.ValueKind == JsonValueKind.String && !fn.GetString().Equals("Online Customer", StringComparison.OrdinalIgnoreCase)) dto.CustomerName = fn.GetString();
                        if (string.IsNullOrEmpty(dto.CustomerName) && objElem.TryGetProperty("recipient_name", out var rn) && rn.ValueKind == JsonValueKind.String) dto.CustomerName = rn.GetString();
                        if (string.IsNullOrEmpty(dto.CustomerName) && objElem.TryGetProperty("customer_name", out var cn2) && cn2.ValueKind == JsonValueKind.String) dto.CustomerName = cn2.GetString();
                        if (string.IsNullOrEmpty(dto.CustomerName) && objElem.TryGetProperty("company_name", out var cmpn) && cmpn.ValueKind == JsonValueKind.String) dto.CustomerName = cmpn.GetString();
                        if (string.IsNullOrEmpty(dto.CustomerName))
                        {
                            string f = objElem.TryGetProperty("first_name", out var fnm) && fnm.ValueKind == JsonValueKind.String ? fnm.GetString() : "";
                            string l = objElem.TryGetProperty("last_name", out var lnm) && lnm.ValueKind == JsonValueKind.String ? lnm.GetString() : "";
                            var full = $"{f} {l}".Trim();
                            if (!string.IsNullOrEmpty(full)) dto.CustomerName = full;
                        }

                        if (string.IsNullOrEmpty(dto.CustomerPhone) && objElem.TryGetProperty("phone_number", out var p) && p.ValueKind == JsonValueKind.String) dto.CustomerPhone = p.GetString();
                        if (string.IsNullOrEmpty(dto.CustomerPhone) && objElem.TryGetProperty("phone", out var p2) && p2.ValueKind == JsonValueKind.String) dto.CustomerPhone = p2.GetString();
                        if (string.IsNullOrEmpty(dto.CustomerPhone) && objElem.TryGetProperty("mobile", out var p3) && p3.ValueKind == JsonValueKind.String) dto.CustomerPhone = p3.GetString();
                        if (string.IsNullOrEmpty(dto.CustomerPhone) && objElem.TryGetProperty("recipient_phone", out var rp) && rp.ValueKind == JsonValueKind.String) dto.CustomerPhone = rp.GetString();
                        if (string.IsNullOrEmpty(dto.CustomerPhone) && objElem.TryGetProperty("customer_phone", out var cp2) && cp2.ValueKind == JsonValueKind.String) dto.CustomerPhone = cp2.GetString();
                    }
                }

                if (string.IsNullOrWhiteSpace(dto.CustomerName) && !string.IsNullOrWhiteSpace(dto.CustomerPhone))
                {
                    dto.CustomerName = "Online Customer";
                }

                // 2. Channel & Fulfillment
                bool fulfillmentDetermined = false;
                if (root.TryGetProperty("metadata", out var metaElem) && metaElem.ValueKind == JsonValueKind.Object)
                {
                    if (metaElem.TryGetProperty("fulfillment_method", out var fmElem) && fmElem.ValueKind == JsonValueKind.String)
                    {
                        var fm = fmElem.GetString();
                        if (!string.IsNullOrWhiteSpace(fm))
                        {
                            dto.IsDelivery = fm.IndexOf("DELIVERY", StringComparison.OrdinalIgnoreCase) >= 0;
                            fulfillmentDetermined = true;
                        }
                    }
                }

                if (!fulfillmentDetermined)
                {
                    string dtStr = "";
                    if (root.TryGetProperty("delivery_type", out var dtElem) && dtElem.ValueKind == JsonValueKind.String)
                        dtStr = dtElem.GetString() ?? "";
                    else if (root.TryGetProperty("fulfillment_type", out var ftElem) && ftElem.ValueKind == JsonValueKind.String)
                        dtStr = ftElem.GetString() ?? "";
                    else if (root.TryGetProperty("delivery_method", out var dmElem) && dmElem.ValueKind == JsonValueKind.String)
                        dtStr = dmElem.GetString() ?? "";
                    else if (root.TryGetProperty("type", out var tElem) && tElem.ValueKind == JsonValueKind.String)
                        dtStr = tElem.GetString() ?? "";

                    if (dtStr.IndexOf("pickup", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        dtStr.IndexOf("takeaway", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        dtStr.IndexOf("dine_in", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        dtStr.IndexOf("in_store", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        dto.IsDelivery = false;
                    }
                    else if (root.TryGetProperty("is_pickup", out var ipElem) && (ipElem.ValueKind == JsonValueKind.True || (ipElem.ValueKind == JsonValueKind.String && ipElem.GetString().Equals("true", StringComparison.OrdinalIgnoreCase))))
                    {
                        dto.IsDelivery = false;
                    }
                    else
                    {
                        dto.IsDelivery = true;
                    }
                }

                // 3. Order-Specific Delivery Address
                if (dto.IsDelivery)
                {
                    if (root.TryGetProperty("delivery_address", out var addrElem))
                    {
                        if (addrElem.ValueKind == JsonValueKind.Object)
                        {
                            var parts = new List<string>();
                            if (addrElem.TryGetProperty("address", out var a) && a.ValueKind == JsonValueKind.String && IsRealAddress(a.GetString())) parts.Add(a.GetString()!.Trim());
                            if (addrElem.TryGetProperty("quarter", out var q) && q.ValueKind == JsonValueKind.String && IsRealAddress(q.GetString())) parts.Add(q.GetString()!.Trim());
                            if (addrElem.TryGetProperty("city", out var c) && c.ValueKind == JsonValueKind.String && IsRealAddress(c.GetString())) parts.Add(c.GetString()!.Trim());
                            if (parts.Count > 0) dto.DeliveryAddress = string.Join(", ", parts);

                            if (addrElem.TryGetProperty("quarter", out var qv) && qv.ValueKind == JsonValueKind.String) dto.DeliveryQuarter = qv.GetString();
                            if (addrElem.TryGetProperty("landmark", out var l) && l.ValueKind == JsonValueKind.String) dto.DeliveryLandmark = l.GetString();
                            if (addrElem.TryGetProperty("directions", out var d) && d.ValueKind == JsonValueKind.String) dto.DeliveryNotes = d.GetString();
                            if (addrElem.TryGetProperty("notes", out var n) && n.ValueKind == JsonValueKind.String) dto.DeliveryNotes = n.GetString();
                            if (addrElem.TryGetProperty("recipient_phone", out var rp) && string.IsNullOrEmpty(dto.CustomerPhone))
                                dto.CustomerPhone = rp.GetString();
                        }
                        else if (addrElem.ValueKind == JsonValueKind.String && IsRealAddress(addrElem.GetString()))
                        {
                            dto.DeliveryAddress = addrElem.GetString()!.Trim();
                        }
                    }

                    if (string.IsNullOrEmpty(dto.DeliveryAddress) && root.TryGetProperty("metadata", out var meta))
                    {
                        if (meta.TryGetProperty("delivery_notes", out var dn) && dn.ValueKind == JsonValueKind.String && IsRealAddress(dn.GetString()))
                            dto.DeliveryAddress = dn.GetString()!.Trim();
                        if (meta.TryGetProperty("landmark", out var lm) && lm.ValueKind == JsonValueKind.String)
                            dto.DeliveryLandmark = lm.GetString();
                    }

                    if (string.IsNullOrEmpty(dto.DeliveryAddress))
                    {
                        string[] custDataKeys = { "customerData", "customer_data", "delivery_info", "shipping_address", "location" };
                        foreach (var cdk in custDataKeys)
                        {
                            if (root.TryGetProperty(cdk, out var cde) && cde.ValueKind == JsonValueKind.Object)
                            {
                                var parts = new List<string>();
                                if (cde.TryGetProperty("delivery_address", out var da) && da.ValueKind == JsonValueKind.String && IsRealAddress(da.GetString())) parts.Add(da.GetString()!.Trim());
                                else if (cde.TryGetProperty("address", out var a) && a.ValueKind == JsonValueKind.String && IsRealAddress(a.GetString())) parts.Add(a.GetString()!.Trim());
                                if (cde.TryGetProperty("quarter", out var q) && q.ValueKind == JsonValueKind.String && IsRealAddress(q.GetString())) parts.Add(q.GetString()!.Trim());
                                if (cde.TryGetProperty("city", out var c) && c.ValueKind == JsonValueKind.String && IsRealAddress(c.GetString())) parts.Add(c.GetString()!.Trim());
                                if (cde.TryGetProperty("region", out var r) && r.ValueKind == JsonValueKind.String && IsRealAddress(r.GetString())) parts.Add(r.GetString()!.Trim());

                                if (parts.Count > 0)
                                {
                                    dto.DeliveryAddress = string.Join(", ", parts);
                                }

                                if (cde.TryGetProperty("notes", out var n) && n.ValueKind == JsonValueKind.String) dto.DeliveryNotes = n.GetString();
                                if (cde.TryGetProperty("landmark", out var l) && l.ValueKind == JsonValueKind.String) dto.DeliveryLandmark = l.GetString();
                                break;
                            }
                        }
                    }

                    if (string.IsNullOrEmpty(dto.DeliveryAddress))
                    {
                        string[] descKeys = { "delivery_description", "address_description", "delivery_location" };
                        foreach (var dk in descKeys)
                        {
                            if (root.TryGetProperty(dk, out var dv) && dv.ValueKind == JsonValueKind.String && IsRealAddress(dv.GetString()))
                            {
                                dto.DeliveryAddress = dv.GetString()!.Trim();
                                break;
                            }
                        }
                    }
                }
                else
                {
                    dto.DeliveryAddress = null;
                }

                // 4. Items list
                if (root.TryGetProperty("items", out var itemsElem) && itemsElem.ValueKind == JsonValueKind.Array)
                {
                    foreach (var itemElem in itemsElem.EnumerateArray())
                    {
                        var name = itemElem.TryGetProperty("name", out var iname) && iname.ValueKind == JsonValueKind.String ? iname.GetString() :
                                   (itemElem.TryGetProperty("description", out var desc) && desc.ValueKind == JsonValueKind.String ? desc.GetString() : "Item");
                        var qty = itemElem.TryGetProperty("quantity", out var q) ? (q.ValueKind == JsonValueKind.Number ? q.GetInt32() : 1) : 1;
                        var price = itemElem.TryGetProperty("unit_price", out var up) && up.ValueKind == JsonValueKind.Number ? up.GetDecimal() :
                                    (itemElem.TryGetProperty("price", out var pr) && pr.ValueKind == JsonValueKind.Number ? pr.GetDecimal() : 
                                    (itemElem.TryGetProperty("unit", out var u) && u.TryGetProperty("price", out var uup) && uup.ValueKind == JsonValueKind.Number ? uup.GetDecimal() : 0m));
                        var total = itemElem.TryGetProperty("total_price", out var tp) && tp.ValueKind == JsonValueKind.Number ? tp.GetDecimal() :
                                    (itemElem.TryGetProperty("total_amount", out var ta) && ta.ValueKind == JsonValueKind.Number ? ta.GetDecimal() : price * qty);

                        dto.Items.Add(new WaitingTransactionItemDto
                        {
                            ProductId = itemElem.TryGetProperty("product_id", out var pid) && pid.ValueKind == JsonValueKind.String ? pid.GetString() ?? "" : "",
                            Name = name ?? "Item",
                            Quantity = qty,
                            Price = price,
                            Total = total
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error parsing raw_json: {ex.Message}");
            }

            return dto;
        }

        public static bool IsRealAddress(string? addr)
        {
            if (string.IsNullOrWhiteSpace(addr)) return false;
            var trimmed = addr.Trim();
            var clean = trimmed.Replace("-", "").Replace("_", "").Replace(" ", "").ToUpperInvariant();

            if (clean == "PICKUP" || clean == "INSTORE" || clean == "INSTOREPICKUP" || 
                clean == "TAKEAWAY" || clean == "DINEIN" || clean == "DELIVERY" ||
                clean == "NA" || clean == "NONE" || clean == "NULL" || clean == "-" || 
                clean == "--" || clean == "---" || clean == "..." || clean == "UNKNOWN" ||
                clean == "LOCATION" || clean == "ADDRESS" || clean == "LOCATIONNOTSPECIFIED" ||
                clean == "INSTORECUSTOMERPICKUP" || clean == "PICKUPINSTORE" || clean == "CUSTOMERPICKUP")
            {
                return false;
            }

            if (trimmed.Length < 2) return false;
            return true;
        }

        /// <summary>
        /// Syncs table status based on seats (if seat selection enabled) AND pending orders.
        /// Respects Reserved/Not Available manual holds.
        /// </summary>
        private static async Task SyncTableStatusFromSeatsAndOrdersAsync(
            SqliteConnection connection, 
            string tableId, 
            SqliteTransaction? transaction = null)
        {
            var currentStatus = await connection.ExecuteScalarAsync<string?>(
                "SELECT status FROM Tables WHERE tableId = @tableId AND isActive = 1",
                new { tableId }, transaction);

            if (string.IsNullOrEmpty(currentStatus))
                return;

            // Manual hold states should not be overwritten
            if (string.Equals(currentStatus, "Reserved", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(currentStatus, "Not Available", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            // Check if there are any pending/active orders on this table
            var orderCount = await connection.ExecuteScalarAsync<long>(
                @"SELECT COUNT(*) FROM WaitingTransactions 
                  WHERE TableId = @tableId AND Status != 'Completed' AND Status != 'Cancelled'",
                new { tableId }, transaction);

            // Check seat occupancy (if seats exist)
            var seatSql = @"
                SELECT COUNT(*) as TotalSeats,
                       SUM(CASE WHEN status = 'Occupied' THEN 1 ELSE 0 END) as OccupiedSeats
                FROM Seats
                WHERE tableId = @tableId AND isActive = 1";

            var seatResult = await connection.QueryFirstOrDefaultAsync<(long TotalSeats, long? OccupiedSeats)>(
                seatSql, new { tableId }, transaction);

            var totalSeats = (int)seatResult.TotalSeats;
            var occupiedSeats = (int)(seatResult.OccupiedSeats ?? 0);

            string newStatus;

            // If there are orders OR any occupied seats, table should be Occupied (or Available if partial)
            if (orderCount > 0 || occupiedSeats > 0)
            {
                // If seat selection is enabled and not all seats are occupied, keep Available
                if (totalSeats > 0 && occupiedSeats < totalSeats)
                    newStatus = "Available"; // Partial occupancy
                else
                    newStatus = "Occupied"; // Full occupancy or orders without seat selection
            }
            else
            {
                newStatus = "Available";
            }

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
                }, transaction);
        }

        private class WaitingTransactionRaw
        {
            public string TransactionId { get; set; } = "";
            public string CartItems { get; set; } = "";
            public string? CustomerId { get; set; }
            public string? TableId { get; set; }
            public int? TableNumber { get; set; }
            public string? TableName { get; set; }
            public int? StaffId { get; set; }
            public string Status { get; set; } = "";
            public string? Notes { get; set; }
            public string? SeatIds { get; set; }
            public string CreatedDate { get; set; } = ""; 
            public string ModifiedDate { get; set; } = "";
        }
    }
}
