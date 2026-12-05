using NutriPath.Api.DTOs;

namespace NutriPath.Api.Services;

public interface IMealService
{
    Task<MealItemResponse> LogItemAsync(Guid userId, LogMealItemRequest request);
    Task<DailyMealsResponse> GetDailyAsync(Guid userId, DateOnly date);
    Task DeleteItemAsync(Guid userId, Guid mealItemId);
    /// <summary>Foods and recipes logged in the last 30 days that can still be logged, most recent first.</summary>
    Task<List<RecentItemDto>> GetRecentAsync(Guid userId, int limit = 20);
}