import { apiClient } from './client';
import type { AllergyMatch } from './foodsApi';
import type { MealItemResponse } from './mealsApi';
import { todayIso } from '@/utils/date';

// Every nutrition figure here is calculated by the backend from the ingredients;
// the app never computes or types recipe totals itself.

export interface RecipeIngredientInput {
  foodId: string | null;
  name: string;
  quantity: number;
  // g, kg, ml, l, tsp, tbsp, cup, piece, slice or serving
  unit: string;
  // 'raw', 'cooked' or 'unknown': the state the ingredient was weighed in.
  state?: string | null;
  // What it actually weighed/measured, when the unit can't be converted otherwise.
  measuredQuantity?: number | null;
  measuredUnit?: string | null;
  note?: string | null;
}

export interface RecipeInput {
  name: string;
  servings: number;
  ingredients: RecipeIngredientInput[];
  finalCookedWeightGrams?: number | null;
  description?: string | null;
  category?: string | null;
  preparationMethod?: string | null;
  dietaryTags?: string[];
  source?: 'manual' | 'ai-assisted';
  // The version being edited; the save is refused (409) if someone saved since.
  expectedVersion?: number;
}

export interface NutrientValue {
  key: string;
  label: string;
  unit: string;
  // null when some ingredient's source doesn't report it: unknown, not zero.
  value: number | null;
  // The total of the ingredients that do report it (a known minimum).
  knownValue: number;
  complete: boolean;
  missingFrom: number;
}

export interface IngredientAnalysis {
  position: number;
  name: string;
  foodId: string | null;
  foodName: string | null;
  source: string | null;
  quantity: number;
  unit: string;
  state: string;
  // Calculated | NeedsMeasurement | Unmatched
  status: string;
  amount: number | null;
  basisUnit: string | null;
  grams: number | null;
  conversionMethod: string | null;
  conversionSource: string | null;
  // What to ask the user when the amount can't be converted.
  question: string | null;
  nutrientStatus: string | null;
  calories: number | null;
  unknownNutrients: string[];
  warnings: string[];
  allergyMatches: AllergyMatch[];
  allergenInfoMissing: boolean;
}

export interface RecipeAnalysis {
  ingredients: IngredientAnalysis[];
  servings: number;
  finalCookedWeightGrams: number | null;
  rawWeightGrams: number | null;
  yieldFactor: number | null;
  allIngredientsResolved: boolean;
  completeness: 'complete' | 'partial' | 'incomplete';
  total: NutrientValue[];
  perServing: NutrientValue[];
  per100g: NutrientValue[] | null;
  warnings: string[];
  assumptions: string[];
  allergyMatches: AllergyMatch[];
  ingredientsWithoutAllergenInfo: number;
}

export interface RecipeSummary {
  id: string;
  name: string;
  category: string | null;
  servings: number;
  caloriesPerServing: number | null;
  completeness: 'complete' | 'partial' | 'incomplete';
  version: number;
  updatedAtUtc: string;
  imageUrl: string | null;
  source: string;
}

export interface RecipeDetail {
  id: string;
  name: string;
  description: string | null;
  imageUrl: string | null;
  category: string | null;
  preparationMethod: string | null;
  servings: number;
  finalCookedWeightGrams: number | null;
  dietaryTags: string[];
  source: string;
  version: number;
  createdAtUtc: string;
  updatedAtUtc: string;
  ingredients: RecipeIngredientInput[];
  analysis: RecipeAnalysis;
}

export interface RecipePortion {
  basis: string;
  amount: number;
  version: number;
  nutrients: NutrientValue[];
}

export interface RecentItem {
  kind: 'Food' | 'Recipe';
  foodId: string | null;
  recipeId: string | null;
  name: string;
  lastQuantity: number;
  lastUnit: string;
  lastServings: number | null;
  lastLoggedAtUtc: string;
  timesLogged: number;
}

export const RECIPE_UNITS = ['g', 'kg', 'ml', 'l', 'tsp', 'tbsp', 'cup', 'piece', 'slice', 'serving'] as const;

export async function listRecipes(query?: string): Promise<RecipeSummary[]> {
  const response = await apiClient.get<RecipeSummary[]>('/api/recipes', { params: query ? { query } : undefined });
  return response.data;
}

export async function getRecipe(id: string): Promise<RecipeDetail> {
  const response = await apiClient.get<RecipeDetail>(`/api/recipes/${id}`);
  return response.data;
}

// Calculates without saving, for the builder's live preview.
export async function analyzeRecipe(input: RecipeInput): Promise<RecipeAnalysis> {
  const response = await apiClient.post<RecipeAnalysis>('/api/recipes/analyze', input);
  return response.data;
}

export async function createRecipe(input: RecipeInput): Promise<RecipeDetail> {
  const response = await apiClient.post<RecipeDetail>('/api/recipes', input);
  return response.data;
}

export async function updateRecipe(id: string, input: RecipeInput): Promise<RecipeDetail> {
  const response = await apiClient.put<RecipeDetail>(`/api/recipes/${id}`, input);
  return response.data;
}

export async function duplicateRecipe(id: string): Promise<RecipeDetail> {
  const response = await apiClient.post<RecipeDetail>(`/api/recipes/${id}/duplicate`);
  return response.data;
}

// Hides the recipe; meals that logged it keep their values.
export async function deleteRecipe(id: string): Promise<void> {
  await apiClient.delete(`/api/recipes/${id}`);
}

export async function getRecipePortion(id: string, portion: { servings?: number; cookedGrams?: number }): Promise<RecipePortion> {
  const response = await apiClient.get<RecipePortion>(`/api/recipes/${id}/portion`, { params: portion });
  return response.data;
}

export async function logRecipe(
  id: string,
  mealType: string,
  portion: { servings?: number; cookedGrams?: number },
  date: string = todayIso()
): Promise<MealItemResponse> {
  const response = await apiClient.post<MealItemResponse>(`/api/recipes/${id}/log`, { mealType, date, ...portion });
  return response.data;
}

export async function getRecentItems(limit = 20): Promise<RecentItem[]> {
  const response = await apiClient.get<RecentItem[]>('/api/meals/recent', { params: { limit } });
  return response.data;
}

/** The nutrient with this key, or undefined. */
export function nutrient(values: NutrientValue[] | null | undefined, key: string): NutrientValue | undefined {
  return values?.find((v) => v.key === key);
}

export interface FoodCandidate {
  foodId: string;
  name: string;
  source: string;
  referenceAmount: number;
  basis: string;
  calories: number;
  isCustom: boolean;
}

export interface ExtractedIngredient {
  position: number;
  name: string;
  searchTerm: string;
  quantity: number | null;
  unit: string | null;
  state: 'raw' | 'cooked' | 'unknown';
  originalText: string;
  // False when the amount isn't written as a number in the user's text: ask them to check it.
  quantityFoundInText: boolean;
  candidates: FoodCandidate[];
  // The closest catalogue match, for the user to confirm or change.
  suggestedFoodId: string | null;
  questions: string[];
}

/** The AI's reading of a recipe. A draft: nothing is saved until the user reviews and saves it. */
export interface RecipeExtraction {
  status: 'ok' | 'needs_clarification' | 'not_a_recipe';
  recipeName: string | null;
  servings: number | null;
  finalCookedWeightGrams: number | null;
  ingredients: ExtractedIngredient[];
  questions: string[];
  notes: string[];
  language: string;
  promptVersion: string;
  provider: string;
  requiresConfirmation: boolean;
}

export async function extractRecipe(text: string, language?: string, answers?: string): Promise<RecipeExtraction> {
  const response = await apiClient.post<RecipeExtraction>('/api/recipes/extract', { text, language, answers }, { timeout: 60000 });
  return response.data;
}
