using System.Threading.Tasks;
using PottaAPI.Models;

namespace PottaAPI.Services.Interfaces
{
    public interface IPosSettingsService
    {
        Task<PosSettingsDto> GetPosSettingsAsync();
        Task<bool> GetEnableSeatSelectionAsync();
    }
}
