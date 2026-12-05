import React from 'react';
import { beforeEach, describe, expect, it, jest } from '@jest/globals';
import { fireEvent, render, screen, waitFor } from '@testing-library/react-native';
import { SafeAreaProvider } from 'react-native-safe-area-context';
import * as recipesApi from '@/api/recipesApi';
import * as mealsApi from '@/api/mealsApi';
import { NutrientTable } from '@/components/NutrientTable';
import { AddEntryScreen } from '@/screens/AddEntryScreen';
import { RecipeDetailScreen } from '@/screens/RecipeDetailScreen';
import { buildRecipeInput, parseAmount, IngredientDraft } from '@/screens/RecipeEditorScreen';
import { RecipeFromTextScreen, toDraftSeed } from '@/screens/RecipeFromTextScreen';

jest.setTimeout(30000); // the first render loads the icon library

const mockNavigation = { navigate: jest.fn(), replace: jest.fn(), goBack: jest.fn() };
let mockParams: Record<string, unknown> = {};
jest.mock('@react-navigation/native', () => ({
  useNavigation: () => mockNavigation,
  useRoute: () => ({ params: mockParams }),
  // jest.mock factories can't use imports, so React is required here.
  // eslint-disable-next-line @typescript-eslint/no-require-imports
  useFocusEffect: (effect: () => void | (() => void)) => require('react').useEffect(effect, []),
}));

jest.mock('@/api/recipesApi', () => ({
  ...(jest.requireActual('@/api/recipesApi') as object),
  getRecentItems: jest.fn(),
  getRecipe: jest.fn(),
  getRecipePortion: jest.fn(),
  logRecipe: jest.fn(),
  analyzeRecipe: jest.fn(),
  extractRecipe: jest.fn(),
}));
jest.mock('@/api/mealsApi', () => ({
  ...(jest.requireActual('@/api/mealsApi') as object),
  logMealItemInUnit: jest.fn(),
}));
jest.mock('@/api/client', () => ({ describeApiError: () => 'error', apiClient: {} }));
jest.mock('@/utils/alert', () => ({ showAlert: jest.fn(), confirmAction: jest.fn() }));

const recipes = jest.mocked(recipesApi);
const meals = jest.mocked(mealsApi);

const metrics = { frame: { x: 0, y: 0, width: 390, height: 844 }, insets: { top: 47, left: 0, right: 0, bottom: 34 } };
const wrap = (ui: React.ReactElement) => <SafeAreaProvider initialMetrics={metrics}>{ui}</SafeAreaProvider>;

const n = (key: string, value: number | null, knownValue = value ?? 0, unit = 'g'): recipesApi.NutrientValue => ({
  key,
  label: key,
  unit,
  value,
  knownValue,
  complete: value !== null,
  missingFrom: value === null ? 1 : 0,
});

beforeEach(() => {
  jest.clearAllMocks();
});

describe('recipe input', () => {
  const draft = (patch: Partial<IngredientDraft> = {}): IngredientDraft => ({
    key: 'k',
    foodId: 'f1',
    foodName: 'Rice',
    name: 'rice',
    quantity: '250',
    unit: 'g',
    state: 'raw',
    measuredQuantity: '',
    measuredUnit: 'g',
    ...patch,
  });

  it('parses amounts, accepting a decimal comma and rejecting zero or text', () => {
    expect(parseAmount('1,5')).toBe(1.5);
    expect(parseAmount('0')).toBeNull();
    expect(parseAmount('-2')).toBeNull();
    expect(parseAmount('abc')).toBeNull();
    expect(parseAmount('')).toBeNull();
  });

  it('builds the request only when every required field is valid', () => {
    expect(buildRecipeInput('Rice', '3', '750', [draft()], 2)).toEqual({
      name: 'Rice',
      servings: 3,
      finalCookedWeightGrams: 750,
      expectedVersion: 2,
      source: 'manual',
      ingredients: [{ foodId: 'f1', name: 'rice', quantity: 250, unit: 'g', state: 'raw', measuredQuantity: null, measuredUnit: null }],
    });
    expect(buildRecipeInput('', '3', '', [draft()])).toBeNull();
    expect(buildRecipeInput('Rice', '0', '', [draft()])).toBeNull();
    expect(buildRecipeInput('Rice', '3', '0', [draft()])).toBeNull(); // zero cooked weight
    expect(buildRecipeInput('Rice', '3', '', [])).toBeNull();
    expect(buildRecipeInput('Rice', '3', '', [draft({ quantity: '' })])).toBeNull();
  });

  it('sends a measured amount with its unit, and keeps unmatched ingredients', () => {
    const input = buildRecipeInput('Oil', '1', '', [draft({ foodId: null, unit: 'tbsp', quantity: '2', measuredQuantity: '27', measuredUnit: 'g' })]);
    expect(input?.ingredients[0]).toMatchObject({ foodId: null, unit: 'tbsp', quantity: 2, measuredQuantity: 27, measuredUnit: 'g' });
  });
});

describe('NutrientTable', () => {
  it('shows unknown values as minimums or "Not listed", never as zero', async () => {
    await render(<NutrientTable values={[n('calories', 420, 420, 'kcal'), n('fiber', null, 3), n('sugar', null, 0)]} keys={['calories', 'fiber', 'sugar']} />);
    expect(screen.getByText('420 kcal')).toBeTruthy();
    expect(screen.getByText('at least 3.0 g')).toBeTruthy();
    expect(screen.getByText('Not listed')).toBeTruthy();
  });
});

describe('describeLoggedAmount', () => {
  it('prefers the unit the user logged in', () => {
    const item = { quantityGrams: 300, quantityUnit: 'g' } as mealsApi.MealItemResponse;
    expect(mealsApi.describeLoggedAmount(item)).toBe('300g');
    expect(mealsApi.describeLoggedAmount({ ...item, originalQuantity: 1.5, originalUnit: 'serving' })).toBe('1.5 serving');
  });
});

describe('AddEntryScreen', () => {
  it('lists the entry methods and re-logs a recent recipe by servings', async () => {
    mockParams = { mealType: 'Lunch', date: '2026-12-05' };
    recipes.getRecentItems.mockResolvedValue([
      { kind: 'Recipe', foodId: null, recipeId: 'r1', name: 'Chicken curry', lastQuantity: 300, lastUnit: 'g', lastServings: 1, lastLoggedAtUtc: '', timesLogged: 3 },
      { kind: 'Food', foodId: 'f1', recipeId: null, name: 'Milk', lastQuantity: 200, lastUnit: 'ml', lastServings: null, lastLoggedAtUtc: '', timesLogged: 1 },
    ]);
    recipes.logRecipe.mockResolvedValue({} as never);
    meals.logMealItemInUnit.mockResolvedValue(undefined);
    await render(wrap(<AddEntryScreen />));

    for (const title of ['Search foods', 'Scan a barcode', 'Add your own food', 'Build a recipe', 'Describe a recipe', 'Saved recipes'])
      expect(screen.getByLabelText(title)).toBeTruthy();

    await fireEvent.press(await screen.findByLabelText('Log Chicken curry again'));
    await waitFor(() => expect(recipes.logRecipe).toHaveBeenCalledWith('r1', 'Lunch', { servings: 1 }, '2026-12-05'));

    await fireEvent.press(screen.getByLabelText('Log Milk again'));
    await waitFor(() => expect(meals.logMealItemInUnit).toHaveBeenCalledWith('f1', 200, 'ml', 'Lunch', '2026-12-05'));
  });
});

describe('RecipeDetailScreen', () => {
  const analysis = (resolved: boolean): recipesApi.RecipeAnalysis => ({
    ingredients: [],
    servings: 4,
    finalCookedWeightGrams: 1200,
    rawWeightGrams: 800,
    yieldFactor: 1.5,
    allIngredientsResolved: resolved,
    completeness: resolved ? 'complete' : 'incomplete',
    total: [n('calories', 1680, 1680, 'kcal')],
    perServing: [n('calories', 420, 420, 'kcal')],
    per100g: [n('calories', 140, 140, 'kcal')],
    warnings: [],
    assumptions: [],
    allergyMatches: resolved ? [] : [{ allergy: 'Peanuts', level: 'ingredient' }],
    ingredientsWithoutAllergenInfo: 0,
  });
  const detail = (resolved: boolean) =>
    ({ id: 'r1', name: 'Chicken rice', servings: 4, finalCookedWeightGrams: 1200, version: 2, source: 'manual', analysis: analysis(resolved) }) as recipesApi.RecipeDetail;

  it('calculates a portion on the server and logs it to the chosen meal', async () => {
    mockParams = { recipeId: 'r1', mealType: 'Dinner', date: '2026-12-05' };
    recipes.getRecipe.mockResolvedValue(detail(true));
    recipes.getRecipePortion.mockResolvedValue({ basis: 'servings', amount: 1, version: 2, nutrients: [n('calories', 420, 420, 'kcal')] });
    recipes.logRecipe.mockResolvedValue({ calories: 420 } as never);
    await render(wrap(<RecipeDetailScreen />));

    await fireEvent.changeText(await screen.findByLabelText('Servings eaten'), '0.5');
    await waitFor(() => expect(recipes.getRecipePortion).toHaveBeenCalledWith('r1', { servings: 0.5 }));
    await fireEvent.press(await screen.findByRole('button', { name: 'Log to Dinner' }));
    await waitFor(() => expect(recipes.logRecipe).toHaveBeenCalledWith('r1', 'Dinner', { servings: 0.5 }, '2026-12-05'));
    expect(mockNavigation.navigate).toHaveBeenCalledWith('LogHome');
  });

  it('blocks logging an incomplete recipe and warns about allergens', async () => {
    mockParams = { recipeId: 'r1' };
    recipes.getRecipe.mockResolvedValue(detail(false));
    await render(wrap(<RecipeDetailScreen />));

    expect(await screen.findByText(/Edit the recipe to finish them before logging/)).toBeTruthy();
    expect(screen.getByText(/Contains your allergens: Peanuts/)).toBeTruthy();
    expect(screen.queryByLabelText('Servings eaten')).toBeNull();
    expect(recipes.logRecipe).not.toHaveBeenCalled();
  });
});

describe('RecipeFromTextScreen', () => {
  const extraction: recipesApi.RecipeExtraction = {
    status: 'needs_clarification',
    recipeName: 'Chicken curry',
    servings: 4,
    finalCookedWeightGrams: null,
    ingredients: [
      {
        position: 0,
        name: 'chicken',
        searchTerm: 'chicken breast, raw',
        quantity: 500,
        unit: 'g',
        state: 'raw',
        originalText: '500g chicken',
        quantityFoundInText: true,
        candidates: [
          { foodId: 'c1', name: 'Chicken breast, raw', source: 'USDA', referenceAmount: 100, basis: 'g', calories: 120, isCustom: false },
          { foodId: 'c2', name: 'Chicken thigh, raw', source: 'USDA', referenceAmount: 100, basis: 'g', calories: 177, isCustom: false },
        ],
        suggestedFoodId: 'c1',
        questions: [],
      },
      {
        position: 1,
        name: 'oil',
        searchTerm: 'coconut oil',
        quantity: 2,
        unit: 'tbsp',
        state: 'unknown',
        originalText: 'some oil',
        quantityFoundInText: false,
        candidates: [],
        suggestedFoodId: null,
        questions: ['How much oil?'],
      },
    ],
    questions: [],
    notes: [],
    language: 'en',
    promptVersion: 'recipe-extraction@1',
    provider: 'Gemini',
    requiresConfirmation: true,
  };

  it('leaves unverified amounts blank and uses only the foods the user chose', () => {
    const seed = toDraftSeed(extraction, { 0: 'c2', 1: null });
    expect(seed).toMatchObject({ name: 'Chicken curry', servings: '4', cooked: '' });
    expect(seed.ingredients[0]).toMatchObject({ foodId: 'c2', foodName: 'Chicken thigh, raw', quantity: '500', unit: 'g', state: 'raw' });
    expect(seed.ingredients[1]).toMatchObject({ foodId: null, quantity: '', unit: 'tbsp' });
  });

  it('reads the text, shows questions and opens the builder to review before anything is saved', async () => {
    mockParams = { mealType: 'Dinner', date: '2026-12-05' };
    recipes.extractRecipe.mockResolvedValue(extraction);
    await render(wrap(<RecipeFromTextScreen />));

    await fireEvent.changeText(screen.getByLabelText('Recipe description'), '500g chicken, some oil, serves 4');
    await fireEvent.press(screen.getByLabelText('Language தமிழ்'));
    await fireEvent.press(screen.getByRole('button', { name: 'Read ingredients' }));
    await waitFor(() => expect(recipes.extractRecipe).toHaveBeenCalledWith('500g chicken, some oil, serves 4', 'ta', undefined));

    expect(await screen.findByText(/How much oil\?/)).toBeTruthy();
    expect(screen.getByText(/isn't written as a number in your text/)).toBeTruthy();
    await fireEvent.press(screen.getByLabelText('Use Chicken thigh, raw for chicken'));
    await fireEvent.press(screen.getByRole('button', { name: 'Review and save' }));

    expect(mockNavigation.replace).toHaveBeenCalledWith('RecipeEditor', {
      mealType: 'Dinner',
      date: '2026-12-05',
      draft: expect.objectContaining({ name: 'Chicken curry' }),
    });
    const draft = (mockNavigation.replace.mock.calls[0] as unknown[])[1] as { draft: { ingredients: { foodId: string | null }[] } };
    expect(draft.draft.ingredients.map((i) => i.foodId)).toEqual(['c2', null]);
  });
});
