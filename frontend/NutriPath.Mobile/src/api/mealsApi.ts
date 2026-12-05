import { apiClient } from './client';
import { todayIso } from '@/utils/date';

export interface MealItemResponse {
  id: string;
  foodName: string;
  quantityGrams: number;
  calories: number;
  proteinGrams: number;
  carbsGrams: number;
  fatGrams: number;
  fiberGrams: number;
  sugarGrams: number;
  sodiumMilligrams: number;
  // 'g' or 'ml': the unit quantityGrams is in.
  quantityUnit?: string;
  // Nutrients this item's source didn't report; the figures above exclude them.
  unknownNutrients?: string[];
  kind?: 'Food' | 'Recipe';
  source?: string | null;
  nutrientStatus?: string | null;
  originalQuantity?: number | null;
  originalUnit?: string | null;
  recipeId?: string | null;
  recipeVersion?: number | null;
  conversionNote?: string | null;
}

export interface MealGroup {
  mealType: string;
  items: MealItemResponse[];
  totalCalories: number;
}

export interface DailyMeals {
  date: string;
  meals: MealGroup[];
  totalCalories: number;
  totalProteinGrams: number;
  totalCarbsGrams: number;
  totalFatGrams: number;
  totalFiberGrams: number;
  // Nutrients some item didn't report, so the day's figure is a known minimum.
  incompleteNutrients?: string[];
  totalSugarGrams?: number;
  totalSodiumMilligrams?: number;
}

// Dates are the user's local yyyy-MM-dd (see utils/date.ts).
export async function logMealItem(foodId: string, quantityGrams: number, mealType: string, date: string = todayIso()) {
  await apiClient.post('/api/meals/items', { foodId, quantityGrams, mealType, date });
}

// Logs an amount in any unit (g, ml, tbsp, piece, ...). The server converts it, and answers 422
// with needsMeasurement when it can't (e.g. mL of a per-gram food with no known density).
export async function logMealItemInUnit(
  foodId: string,
  quantity: number,
  unit: string,
  mealType: string,
  date: string = todayIso()
) {
  await apiClient.post('/api/meals/items', { foodId, quantityGrams: 0, quantity, unit, mealType, date });
}

/** How a logged item's amount reads: "1.5 serving", "200 ml", "150 g". */
export function describeLoggedAmount(item: MealItemResponse): string {
  if (item.originalQuantity != null && item.originalUnit) return `${item.originalQuantity} ${item.originalUnit}`;
  return `${item.quantityGrams}${item.quantityUnit ?? 'g'}`;
}

export async function getDailyMeals(date: string = todayIso()): Promise<DailyMeals> {
  const response = await apiClient.get<DailyMeals>('/api/meals/daily', { params: { date } });
  return response.data;
}

export async function deleteMealItem(id: string) {
  await apiClient.delete(`/api/meals/items/${id}`);
}
