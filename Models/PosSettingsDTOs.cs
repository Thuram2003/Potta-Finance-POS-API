namespace PottaAPI.Models
{
    /// <summary>
    /// Branch POS preferences from the desktop Profile table.
    /// Mobile and other clients should honor these when choosing table/seat UX.
    /// </summary>
    public class PosSettingsDto
    {
        /// <summary>standard | table service</summary>
        public string OperationMode { get; set; } = "standard";

        /// <summary>floorplan | dialog</summary>
        public string TableSelectionMode { get; set; } = "floorplan";

        /// <summary>
        /// When false, orders attach to the table only — do not show seat pickers
        /// or require seatIds. When true, seat selection after table pick is expected.
        /// </summary>
        public bool EnableSeatSelection { get; set; } = true;

        public bool RestaurantMode { get; set; }

        public bool IsTableServiceMode =>
            string.Equals(OperationMode, "table service", StringComparison.OrdinalIgnoreCase);
    }
}
