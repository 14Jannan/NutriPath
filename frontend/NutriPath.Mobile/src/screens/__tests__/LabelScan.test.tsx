import React from 'react';
import { beforeEach, describe, expect, it, jest } from '@jest/globals';
import { fireEvent, render, screen, waitFor } from '@testing-library/react-native';
import { SafeAreaProvider } from 'react-native-safe-area-context';
import * as foodsApi from '@/api/foodsApi';
import * as recipesApi from '@/api/recipesApi';
import { LabelScanScreen, toPrefill } from '@/screens/LabelScanScreen';
import { AddFoodScreen } from '@/screens/AddFoodScreen';
import { RecipeEditorScreen } from '@/screens/RecipeEditorScreen';

jest.setTimeout(30000); // the first render loads the icon library

const mockNavigation = { navigate: jest.fn(), replace: jest.fn(), goBack: jest.fn(), popTo: jest.fn() };
let mockParams: Record<string, unknown> = {};
jest.mock('@react-navigation/native', () => ({
  useNavigation: () => mockNavigation,
  useRoute: () => ({ params: mockParams }),
  useIsFocused: () => true,
}));
jest.mock('expo-camera', () => {
  // eslint-disable-next-line @typescript-eslint/no-require-imports -- jest.mock factories can't use imports
  const { View } = require('react-native');
  return { useCameraPermissions: () => [{ granted: true, canAskAgain: true }, jest.fn()], CameraView: () => <View testID="camera" /> };
});
jest.mock('@/api/foodsApi', () => ({
  getLabelScanStatus: jest.fn(),
  parseLabelText: jest.fn(),
  scanLabelPhoto: jest.fn(),
  createFood: jest.fn(),
  updateFood: jest.fn(),
  getFoodById: jest.fn(),
  searchFoods: jest.fn(),
}));
jest.mock('@/api/recipesApi', () => ({
  ...(jest.requireActual('@/api/recipesApi') as object),
  analyzeRecipe: jest.fn(() => new Promise(() => {})),
}));
jest.mock('@/utils/alert', () => ({ showAlert: jest.fn(), confirmAction: jest.fn() }));

const foods = jest.mocked(foodsApi);
jest.mocked(recipesApi);

const metrics = { frame: { x: 0, y: 0, width: 390, height: 844 }, insets: { top: 47, left: 0, right: 0, bottom: 34 } };
const wrap = (ui: React.ReactElement) => <SafeAreaProvider initialMetrics={metrics}>{ui}</SafeAreaProvider>;

const reading: foodsApi.LabelReading = {
  basis: 'ml',
  basisFound: true,
  calories: 64,
  proteinGrams: 3.3,
  carbsGrams: 4.8,
  fatGrams: 3.6,
  saturatedFatGrams: 2.3,
  transFatGrams: null,
  fiberGrams: null,
  sugarGrams: 4.8,
  addedSugarGrams: null,
  sodiumMilligrams: 44,
  servingAmount: 200,
  servingUnit: 'ml',
  servingLabel: 'Serving size 200 ml',
  found: ['Energy', 'Protein', 'Carbohydrate', 'Fat'],
  missing: [],
  derived: ['Sodium was calculated from salt (salt × 400 mg per g).'],
  warnings: [],
  hasCoreValues: true,
};

beforeEach(() => {
  jest.clearAllMocks();
});

describe('LabelScanScreen', () => {
  it('reads pasted text when photo scanning is not set up, then opens the form to check', async () => {
    mockParams = { mealType: 'Breakfast', date: '2026-12-05' };
    foods.getLabelScanStatus.mockResolvedValue({ imageScanAvailable: false, provider: null });
    foods.parseLabelText.mockResolvedValue({ reading, ocrProvider: null, recognisedText: null });
    await render(wrap(<LabelScanScreen />));

    await waitFor(() => expect(foods.getLabelScanStatus).toHaveBeenCalled());
    expect(screen.queryByTestId('camera')).toBeNull();
    await fireEvent.changeText(screen.getByLabelText('Label text'), 'Per 100 ml\nEnergy 64 kcal');
    await fireEvent.press(screen.getByRole('button', { name: 'Read values' }));

    expect(await screen.findByText('Per 100 mL')).toBeTruthy();
    expect(screen.getByText(/calculated from salt/)).toBeTruthy();
    await fireEvent.press(screen.getByRole('button', { name: 'Check and save' }));
    expect(mockNavigation.replace).toHaveBeenCalledWith('AddFood', { mealType: 'Breakfast', date: '2026-12-05', prefill: toPrefill(reading) });
  });

  it('shows the camera when a provider is configured', async () => {
    mockParams = { mealType: 'Breakfast', date: '2026-12-05' };
    foods.getLabelScanStatus.mockResolvedValue({ imageScanAvailable: true, provider: 'google-vision' });
    await render(wrap(<LabelScanScreen />));
    expect(await screen.findByTestId('camera')).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Take photo' })).toBeTruthy();
  });
});

describe('AddFoodScreen with label values', () => {
  it('pre-fills the values and saves them per 100 mL with the label serving', async () => {
    mockParams = { mealType: 'Breakfast', date: '2026-12-05', name: 'Milk', prefill: toPrefill(reading) };
    foods.createFood.mockResolvedValue({ id: 'f9', name: 'Milk' } as never);
    await render(wrap(<AddFoodScreen />));

    expect(screen.getByText(/Read from the label/)).toBeTruthy();
    expect(screen.getByDisplayValue('64')).toBeTruthy();
    await fireEvent.press(screen.getByRole('button', { name: 'Save and choose portion' }));
    await waitFor(() =>
      expect(foods.createFood).toHaveBeenCalledWith(
        expect.objectContaining({
          name: 'Milk',
          calories: 64,
          saturatedFatGrams: 2.3,
          fiberGrams: undefined, // not on the label: unknown, not zero
          basis: 'ml',
          servingAmount: 200,
          servingLabel: 'Serving size 200 ml',
        })
      )
    );
  });
});

describe('RecipeEditorScreen with a scanned product', () => {
  it('adds a product scanned from the builder once, with its basis unit', async () => {
    mockParams = { scanned: { foodId: 'p1', name: 'Coconut milk (Brand)', basis: 'ml', nonce: 7 } };
    await render(wrap(<RecipeEditorScreen />));
    expect(screen.getAllByText('Matched: Coconut milk (Brand)')).toHaveLength(1);

    await fireEvent.press(screen.getByLabelText('Scan a barcode for an ingredient'));
    expect(mockNavigation.navigate).toHaveBeenCalledWith('BarcodeScan', expect.objectContaining({ forRecipe: true }));
  });
});
