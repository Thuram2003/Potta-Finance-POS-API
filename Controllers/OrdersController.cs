using Microsoft.AspNetCore.Mvc;
using PottaAPI.Models;
using PottaAPI.Models.Common;
using PottaAPI.Services.Interfaces;

namespace PottaAPI.Controllers
{
    /// <summary>
    /// Orders API Controller - Manages waiting transactions for remote devices
    /// </summary>
    [ApiController]
    [Route("api/[controller]")]
    public class OrdersController : ControllerBase
    {
        private readonly IOrderService _orderService;

        public OrdersController(IOrderService orderService)
        {
            _orderService = orderService;
        }

        /// <summary>
        /// Create a new waiting transaction (mobile order)
        /// POST /api/orders
        /// </summary>
        /// <param name="order">Order creation request with staff ID and items</param>
        /// <returns>Transaction ID of created order</returns>
        /// <remarks>
        /// Sample request:
        /// 
        ///     POST /api/orders
        ///     {
        ///       "staffId": 1,
        ///       "customerId": "CUST001",
        ///       "tableId": "TBL001",
        ///       "tableNumber": 5,
        ///       "tableName": "Table 5",
        ///       "items": [
        ///         {
        ///           "productId": "PROD001",
        ///           "name": "Burger",
        ///           "quantity": 2,
        ///           "price": 5000,
        ///           "discount": 0,
        ///           "taxId": "TAX001",
        ///           "taxable": true,
        ///           "unitType": "Base",
        ///           "unitsPerPackage": 1,
        ///           "appliedModifiers": [
        ///             {
        ///               "modifierId": "MOD001",
        ///               "modifierName": "Extra Cheese",
        ///               "priceChange": 500
        ///             }
        ///           ]
        ///         }
        ///       ]
        ///     }
        /// 
        /// </remarks>
        /// <response code="200">Order created successfully</response>
        /// <response code="400">Invalid request data</response>
        /// <response code="500">Server error</response>
        [HttpPost]
        [ProducesResponseType(typeof(ApiResponseDto<string>), 200)]
        [ProducesResponseType(typeof(ErrorResponseDto), 400)]
        [ProducesResponseType(typeof(ErrorResponseDto), 500)]
        public async Task<ActionResult<ApiResponseDto<string>>> CreateOrder([FromBody] CreateWaitingTransactionDto order)
        {
            try
            {
                // Ensure a valid StaffId is assigned (fallback to 1 if not provided or <= 0)
                if (order.StaffId <= 0)
                {
                    order.StaffId = 1;
                }

                if (order.Items == null || !order.Items.Any())
                {
                    return BadRequest(new ErrorResponseDto
                    {
                        Error = "Order must contain at least one item",
                        Details = "Items list cannot be empty"
                    });
                }

                // Normalize and validate each item has required fields (like POS system)
                foreach (var item in order.Items)
                {
                    // Fallback to alias properties if needed
                    if (string.IsNullOrWhiteSpace(item.ProductId) && !string.IsNullOrWhiteSpace(item.Id))
                    {
                        item.ProductId = item.Id;
                    }

                    if (string.IsNullOrWhiteSpace(item.Name))
                    {
                        if (!string.IsNullOrWhiteSpace(item.Title))
                            item.Name = item.Title;
                        else if (!string.IsNullOrWhiteSpace(item.ProductName))
                            item.Name = item.ProductName;
                    }

                    if (item.Price == 0 && item.SalesPrice.HasValue && item.SalesPrice.Value > 0)
                    {
                        item.Price = item.SalesPrice.Value;
                    }

                    if (item.Quantity <= 0)
                    {
                        item.Quantity = 1;
                    }

                    if (string.IsNullOrWhiteSpace(item.ProductId) || string.IsNullOrWhiteSpace(item.Name))
                    {
                        return BadRequest(new ErrorResponseDto
                        {
                            Error = "Invalid item data",
                            Details = "Each item must have ProductId and Name"
                        });
                    }

                    if (item.Price < 0)
                    {
                        return BadRequest(new ErrorResponseDto
                        {
                            Error = "Invalid item values",
                            Details = "Price cannot be negative"
                        });
                    }

                    // Calculate total for each item (like CartItem does)
                    item.Total = item.SubTotal;
                }

                // Calculate total from items (like the POS system does)
                var totalAmount = order.Items.Sum(item => (double)item.SubTotal);
                if (totalAmount < 0)
                {
                    return BadRequest(new ErrorResponseDto
                    {
                        Error = "Invalid total amount",
                        Details = "Order total cannot be negative"
                    });
                }

                var transactionId = await _orderService.CreateWaitingTransactionAsync(order);

                return Ok(new ApiResponseDto<string>
                {
                    Success = true,
                    Message = $"Order created successfully with ID: {transactionId}",
                    Data = transactionId
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new ErrorResponseDto
                {
                    Error = "Failed to create order",
                    Details = ex.Message
                });
            }
        }

        /// <summary>
        /// Get all waiting transactions (like POS system GetAllWaitingTransactions)
        /// </summary>
        [HttpGet("waiting")]
        public async Task<ActionResult<ApiResponseDto<List<WaitingTransactionDto>>>> GetWaitingTransactions([FromQuery] int? staffId = null)
        {
            try
            {
                var transactions = await _orderService.GetWaitingTransactionsAsync(staffId);
                
                if (transactions == null)
                {
                    return Ok(new ApiResponseDto<List<WaitingTransactionDto>>
                    {
                        Success = true,
                        Message = "No waiting transactions found",
                        Data = new List<WaitingTransactionDto>()
                    });
                }

                return Ok(new ApiResponseDto<List<WaitingTransactionDto>>
                {
                    Success = true,
                    Message = $"Retrieved {transactions.Count} waiting transactions",
                    Data = transactions
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new ErrorResponseDto
                {
                    Error = "Failed to retrieve waiting transactions",
                    Details = $"Database error: {ex.Message}"
                });
            }
        }

        /// <summary>
        /// Get a specific waiting transaction by ID
        /// </summary>
        [HttpGet("waiting/{transactionId}")]
        public async Task<ActionResult<ApiResponseDto<WaitingTransactionDto>>> GetWaitingTransactionById(string transactionId)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(transactionId))
                {
                    return BadRequest(new ErrorResponseDto
                    {
                        Error = "Transaction ID is required",
                        Details = "TransactionId cannot be empty"
                    });
                }

                var transaction = await _orderService.GetWaitingTransactionByIdAsync(transactionId);

                if (transaction == null)
                {
                    return NotFound(new ErrorResponseDto
                    {
                        Error = "Transaction not found",
                        Details = $"No waiting transaction found with ID: {transactionId}"
                    });
                }

                return Ok(new ApiResponseDto<WaitingTransactionDto>
                {
                    Success = true,
                    Message = "Transaction retrieved successfully",
                    Data = transaction
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new ErrorResponseDto
                {
                    Error = "Failed to retrieve transaction",
                    Details = $"Database error: {ex.Message}"
                });
            }
        }

        /// <summary>
        /// Update waiting transaction status
        /// </summary>
        [HttpPut("waiting/{transactionId}/status")]
        public async Task<ActionResult<ApiResponseDto<bool>>> UpdateTransactionStatus(
            string transactionId, 
            [FromBody] UpdateTransactionStatusDto request)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(transactionId))
                {
                    return BadRequest(new ErrorResponseDto
                    {
                        Error = "Transaction ID is required",
                        Details = "TransactionId cannot be empty"
                    });
                }

                if (string.IsNullOrWhiteSpace(request?.Status))
                {
                    return BadRequest(new ErrorResponseDto
                    {
                        Error = "Status is required",
                        Details = "Status field cannot be empty"
                    });
                }

                var success = await _orderService.UpdateWaitingTransactionStatusAsync(transactionId, request.Status);

                if (!success)
                {
                    return NotFound(new ErrorResponseDto
                    {
                        Error = "Transaction not found",
                        Details = $"No waiting transaction found with ID: {transactionId}"
                    });
                }

                return Ok(new ApiResponseDto<bool>
                {
                    Success = true,
                    Message = $"Transaction {transactionId} updated successfully",
                    Data = true
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new ErrorResponseDto
                {
                    Error = "Failed to update transaction status",
                    Details = $"Database error: {ex.Message}"
                });
            }
        }

        /// <summary>
        /// Delete a waiting transaction (like POS system DeleteWaitingTransaction)
        /// </summary>
        [HttpDelete("waiting/{transactionId}")]
        public async Task<ActionResult<ApiResponseDto<bool>>> DeleteWaitingTransaction(string transactionId)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(transactionId))
                {
                    return BadRequest(new ErrorResponseDto
                    {
                        Error = "Transaction ID is required",
                        Details = "TransactionId cannot be empty"
                    });
                }

                var success = await _orderService.DeleteWaitingTransactionAsync(transactionId);

                if (!success)
                {
                    return NotFound(new ErrorResponseDto
                    {
                        Error = "Transaction not found",
                        Details = $"No waiting transaction found with ID: {transactionId}"
                    });
                }

                return Ok(new ApiResponseDto<bool>
                {
                    Success = true,
                    Message = $"Transaction {transactionId} deleted successfully",
                    Data = true
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new ErrorResponseDto
                {
                    Error = "Failed to delete transaction",
                    Details = $"Database error: {ex.Message}"
                });
            }
        }


        /// <summary>
        /// Update cart items for an existing waiting transaction
        /// </summary>
        [HttpPut("waiting/{transactionId}/items")]
        public async Task<ActionResult<ApiResponseDto<bool>>> UpdateTransactionItems(
            string transactionId,
            [FromBody] UpdateTransactionItemsDto request)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(transactionId))
                    return BadRequest(new ErrorResponseDto
                    {
                        Error = "Transaction ID is required",
                        Details = "TransactionId cannot be empty"
                    });

                if (request?.Items == null || !request.Items.Any())
                    return BadRequest(new ErrorResponseDto
                    {
                        Error = "Items list is required",
                        Details = "Cannot update with empty items list"
                    });

                // Validate each item
                foreach (var item in request.Items)
                {
                    if (string.IsNullOrEmpty(item.ProductId) || string.IsNullOrEmpty(item.Name))
                        return BadRequest(new ErrorResponseDto
                        {
                            Error = "Invalid item data",
                            Details = "Each item must have ProductId and Name"
                        });

                    if (item.Quantity <= 0 || item.Price < 0)
                        return BadRequest(new ErrorResponseDto
                        {
                            Error = "Invalid item values",
                            Details = "Quantity must be > 0 and Price cannot be negative"
                        });
                }

                // Check transaction exists first
                var existing = await _orderService.GetWaitingTransactionByIdAsync(transactionId);
                if (existing == null)
                    return NotFound(new ErrorResponseDto
                    {
                        Error = "Transaction not found",
                        Details = $"No waiting transaction found with ID: {transactionId}"
                    });

                var success = await _orderService.UpdateWaitingTransactionItemsAsync(
                    transactionId, request.Items, request.StaffId);

                return Ok(new ApiResponseDto<bool>
                {
                    Success = true,
                    Message = $"Transaction {transactionId} items updated successfully",
                    Data = true
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new ErrorResponseDto
                {
                    Error = "Failed to update transaction items",
                    Details = ex.Message
                });
            }
        }


        /// <summary>
        /// Get orders for a specific table
        /// </summary>
        [HttpGet("table/{tableId}")]
        public async Task<ActionResult<ApiResponseDto<List<WaitingTransactionDto>>>> GetOrdersByTable(string tableId)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(tableId))
                {
                    return BadRequest(new ErrorResponseDto
                    {
                        Error = "Table ID is required",
                        Details = "TableId cannot be empty"
                    });
                }

                var orders = await _orderService.GetOrdersByTableAsync(tableId);

                return Ok(new ApiResponseDto<List<WaitingTransactionDto>>
                {
                    Success = true,
                    Message = $"Retrieved {orders.Count} orders for table",
                    Data = orders
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new ErrorResponseDto
                {
                    Error = "Failed to retrieve orders by table",
                    Details = ex.Message
                });
            }
        }

        /// <summary>
        /// Get orders for a specific customer
        /// </summary>
        [HttpGet("customer/{customerId}")]
        public async Task<ActionResult<ApiResponseDto<List<WaitingTransactionDto>>>> GetOrdersByCustomer(string customerId)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(customerId))
                {
                    return BadRequest(new ErrorResponseDto
                    {
                        Error = "Customer ID is required",
                        Details = "CustomerId cannot be empty"
                    });
                }

                var orders = await _orderService.GetOrdersByCustomerAsync(customerId);

                return Ok(new ApiResponseDto<List<WaitingTransactionDto>>
                {
                    Success = true,
                    Message = $"Retrieved {orders.Count} orders for customer",
                    Data = orders
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new ErrorResponseDto
                {
                    Error = "Failed to retrieve orders by customer",
                    Details = ex.Message
                });
            }
        }

        /// <summary>
        /// Get all online catalogue orders from the OnlineOrders table
        /// GET /api/orders/online
        /// </summary>
        [HttpGet("online")]
        public async Task<ActionResult<ApiResponseDto<List<OnlineOrderDto>>>> GetOnlineOrders([FromQuery] string? status = null)
        {
            try
            {
                var orders = await _orderService.GetOnlineOrdersAsync(status);
                return Ok(new ApiResponseDto<List<OnlineOrderDto>>
                {
                    Success = true,
                    Message = $"Retrieved {orders.Count} online orders",
                    Data = orders
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new ErrorResponseDto
                {
                    Error = "Failed to retrieve online orders",
                    Details = ex.Message
                });
            }
        }

        /// <summary>
        /// Get a specific online catalogue order by cloud ID or order number
        /// GET /api/orders/online/{id}
        /// </summary>
        [HttpGet("online/{id}")]
        public async Task<ActionResult<ApiResponseDto<OnlineOrderDto>>> GetOnlineOrderById(string id)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(id))
                {
                    return BadRequest(new ErrorResponseDto
                    {
                        Error = "Order ID is required",
                        Details = "ID cannot be empty"
                    });
                }

                var order = await _orderService.GetOnlineOrderByIdAsync(id);
                if (order == null)
                {
                    return NotFound(new ErrorResponseDto
                    {
                        Error = "Online order not found",
                        Details = $"No online order found with ID or Order Number: {id}"
                    });
                }

                return Ok(new ApiResponseDto<OnlineOrderDto>
                {
                    Success = true,
                    Message = "Online order retrieved successfully",
                    Data = order
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new ErrorResponseDto
                {
                    Error = "Failed to retrieve online order",
                    Details = ex.Message
                });
            }
        }

        /// <summary>
        /// Update status of an online catalogue order
        /// PUT /api/orders/online/{id}/status
        /// </summary>
        [HttpPut("online/{id}/status")]
        public async Task<ActionResult<ApiResponseDto<bool>>> UpdateOnlineOrderStatus(
            string id,
            [FromBody] UpdateOnlineOrderStatusDto request)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(id))
                {
                    return BadRequest(new ErrorResponseDto
                    {
                        Error = "Order ID is required",
                        Details = "ID cannot be empty"
                    });
                }

                if (string.IsNullOrWhiteSpace(request?.Status))
                {
                    return BadRequest(new ErrorResponseDto
                    {
                        Error = "Status is required",
                        Details = "Status field cannot be empty"
                    });
                }

                var success = await _orderService.UpdateOnlineOrderStatusAsync(id, request.Status, request.PaymentMethod, request.Note, request.OrderStatus);
                if (!success)
                {
                    return NotFound(new ErrorResponseDto
                    {
                        Error = "Online order not found",
                        Details = $"No online order found with ID or Order Number: {id}"
                    });
                }

                return Ok(new ApiResponseDto<bool>
                {
                    Success = true,
                    Message = $"Online order {id} status updated to {request.Status}",
                    Data = true
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new ErrorResponseDto
                {
                    Error = "Failed to update online order status",
                    Details = ex.Message
                });
            }
        }
    }
}
