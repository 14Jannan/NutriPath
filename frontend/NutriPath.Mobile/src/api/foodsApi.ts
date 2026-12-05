import { apiClient } from './client';

export interface FoodSearchResult {
  id: string;
  name: string;
  servingSizeGrams: number;
  calories: number;
  proteinGrams: number;
  carbsGrams: number;
  fatGrams: number;
  // null = the source didn't report it (unknown), which is not the same as 0.
  fiberGrams: number | null;
  sugarGrams: number | null;
  sodiumMilligrams: number | null;
  sourceName: string;
  // True for a food this user added themselves (private to them).
  isCustom: boolean;
  // 'g' when nutrients are per servingSizeGrams grams, 'ml' when per millilitres.
  basis?: 'g' | 'ml';
  // Legacy | SourceReported | UserEntered | Estimated | Verified
  nutrientStatus?: string;
  saturatedFatGrams?: number | null;
  transFatGrams?: number | null;
  addedSugarGrams?: number | null;
  sourceUrl?: string | null;
  allergens?: string | null;
}

// Nutrients per 100 g, as on most package labels. Mirrors CreateFoodRequest.
export interface NewFood {
  name: string;
  calories: number;
  proteinGrams: number;
  carbsGrams: number;
  fatGrams: number;
  fiberGrams?: number;
  sugarGrams?: number;
  sodiumMilligrams?: number;
  // 'ml' for a per-100 mL label; defaults to 'g'.
  basis?: 'g' | 'ml';
  saturatedFatGrams?: number;
  transFatGrams?: number;
  addedSugarGrams?: number;
  servingAmount?: number;
  servingLabel?: string;
  allergens?: string;
}

export async function searchFoods(query: string): Promise<FoodSearchResult[]> {
  const response = await apiClient.get<FoodSearchResult[]>('/api/foods/search', { params: { query } });
  return response.data;
}

export async function getFoodById(id: string): Promise<FoodSearchResult> {
  const response = await apiClient.get<FoodSearchResult>(`/api/foods/${id}`);
  return response.data;
}

// Adds a private food for something the catalog doesn't have.
export async function createFood(food: NewFood): Promise<FoodSearchResult> {
  const response = await apiClient.post<FoodSearchResult>('/api/foods', food);
  return response.data;
}

// Edits one of the user's own foods. Meals already logged keep their values.
export async function updateFood(id: string, food: NewFood): Promise<FoodSearchResult> {
  const response = await apiClient.put<FoodSearchResult>(`/api/foods/${id}`, food);
  return response.data;
}

// Deletes one of the user's own foods (not allowed if it's in their log).
export async function deleteFood(id: string): Promise<void> {
  await apiClient.delete(`/api/foods/${id}`);
}

export interface AllergyMatch {
  allergy: string;
  // "contains" (declared), "may contain" (traces), "ingredient" (in the ingredient list) or
  // "unknown" (the product lists no allergen or ingredient information to check).
  level: 'contains' | 'may contain' | 'ingredient' | 'unknown';
}

/** A scanned product saved to the catalogue (per 100 g or 100 mL), with this user's allergy check. */
export interface PackagedImport {
  food: FoodSearchResult;
  barcode: string;
  brand: string | null;
  imageUrl: string | null;
  ingredients: string | null;
  allergens: string | null;
  mayContain: string | null;
  // True when the source declared no allergen information at all: unknown, not "none".
  allergenInfoMissing: boolean;
  allergyMatches: AllergyMatch[];
  sourceName: string;
  sourceUrl: string;
  sourceUpdatedAt: string | null;
  measurementBasis: string;
  basis?: 'g' | 'ml';
  // False when the source didn't say weight or volume: ask the user to check the label.
  basisConfirmed?: boolean;
  missingNutrients?: string[];
  derivedValues?: string[];
  serving?: FoodPortion | null;
  warnings?: string[];
}

export interface FoodPortion {
  id: string;
  unit: string;
  label: string;
  amount: number;
  basisUnit: 'g' | 'ml';
  source: string;
  isMine: boolean;
}

export async function getFoodPortions(foodId: string): Promise<FoodPortion[]> {
  const response = await apiClient.get<FoodPortion[]>(`/api/foods/${foodId}/portions`);
  return response.data;
}

export async function addFoodPortion(foodId: string, portion: { unit: string; label: string; amount: number }): Promise<FoodPortion> {
  const response = await apiClient.post<FoodPortion>(`/api/foods/${foodId}/portions`, portion);
  return response.data;
}

export async function importBarcode(barcode: string): Promise<PackagedImport> {
  const response = await apiClient.post<PackagedImport>(`/api/foods/barcode/${encodeURIComponent(barcode)}/import`);
  return response.data;
}

/** A nutrition label as read by the backend, per 100 g or 100 mL. null = not found (unknown, not zero). */
export interface LabelReading {
  basis: 'g' | 'ml' | null;
  basisFound: boolean;
  calories: number | null;
  proteinGrams: number | null;
  carbsGrams: number | null;
  fatGrams: number | null;
  saturatedFatGrams: number | null;
  transFatGrams: number | null;
  fiberGrams: number | null;
  sugarGrams: number | null;
  addedSugarGrams: number | null;
  sodiumMilligrams: number | null;
  servingAmount: number | null;
  servingUnit: string | null;
  servingLabel: string | null;
  found: string[];
  missing: string[];
  derived: string[];
  warnings: string[];
  hasCoreValues: boolean;
}

export interface LabelScan {
  reading: LabelReading;
  ocrProvider: string | null;
  recognisedText: string | null;
}

export async function getLabelScanStatus(): Promise<{ imageScanAvailable: boolean; provider: string | null }> {
  const response = await apiClient.get('/api/foods/label/status');
  return response.data;
}

export async function parseLabelText(text: string): Promise<LabelScan> {
  const response = await apiClient.post<LabelScan>('/api/foods/label/parse', { text });
  return response.data;
}

// Uploads a label photo for text recognition. The photo isn't stored.
export async function scanLabelPhoto(uri: string): Promise<LabelScan> {
  const form = new FormData();
  form.append('image', { uri, name: 'label.jpg', type: 'image/jpeg' } as unknown as Blob);
  const response = await apiClient.post<LabelScan>('/api/foods/label/scan', form, {
    headers: { 'Content-Type': 'multipart/form-data' },
    timeout: 60000,
  });
  return response.data;
}
