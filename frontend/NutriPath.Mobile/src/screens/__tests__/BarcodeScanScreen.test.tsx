import React from 'react';
import { beforeEach, describe, expect, it, jest } from '@jest/globals';
import { fireEvent, render, screen, waitFor } from '@testing-library/react-native';
import { SafeAreaProvider } from 'react-native-safe-area-context';
import { AxiosError, AxiosHeaders } from 'axios';
import * as foodsApi from '@/api/foodsApi';
import { BarcodeScanScreen, looksLikeBarcode } from '@/screens/BarcodeScanScreen';

jest.setTimeout(30000); // the first render loads the icon library

const mockNavigation = { navigate: jest.fn(), replace: jest.fn(), goBack: jest.fn() };
jest.mock('@react-navigation/native', () => ({
  useNavigation: () => mockNavigation,
  useRoute: () => ({ params: { mealType: 'Lunch', date: '2026-12-05' } }),
  useIsFocused: () => true,
}));

let mockPermission: { granted: boolean; canAskAgain: boolean } | null = { granted: true, canAskAgain: true };
const mockRequest = jest.fn();
let mockScan: ((result: { type: string; data: string }) => void) | undefined;
jest.mock('expo-camera', () => {
  const { View } = require('react-native');
  return {
    useCameraPermissions: () => [mockPermission, mockRequest],
    CameraView: (props: { onBarcodeScanned?: (r: { type: string; data: string }) => void }) => {
      mockScan = props.onBarcodeScanned;
      return <View testID="camera" />;
    },
  };
});

jest.mock('@/api/foodsApi', () => ({ importBarcode: jest.fn() }));
const api = jest.mocked(foodsApi);

const product = (overrides: Partial<foodsApi.PackagedImport> = {}): foodsApi.PackagedImport => ({
  food: { id: 'f1', name: 'Cream crackers (Maliban)', servingSizeGrams: 100, calories: 440, proteinGrams: 9, carbsGrams: 70, fatGrams: 14, fiberGrams: 3, sugarGrams: 4, sodiumMilligrams: 480, sourceName: 'Open Food Facts', isCustom: false },
  barcode: '4006381333931', brand: 'Maliban', imageUrl: null, ingredients: 'Wheat flour', allergens: 'Gluten', mayContain: 'Peanuts',
  allergenInfoMissing: false, allergyMatches: [], sourceName: 'Open Food Facts', sourceUrl: 'https://world.openfoodfacts.org/product/4006381333931',
  sourceUpdatedAt: null, measurementBasis: 'per 100 g', ...overrides,
});

const metrics = { frame: { x: 0, y: 0, width: 390, height: 844 }, insets: { top: 47, left: 0, right: 0, bottom: 34 } };
const renderScreen = () => render(<SafeAreaProvider initialMetrics={metrics}><BarcodeScanScreen /></SafeAreaProvider>);

function httpError(status: number, message: string) {
  const headers = new AxiosHeaders();
  return new AxiosError(message, String(status), undefined, undefined, { status, statusText: '', headers, config: { headers }, data: { message } });
}

beforeEach(() => {
  jest.clearAllMocks();
  mockPermission = { granted: true, canAskAgain: true };
  mockScan = undefined;
});

describe('BarcodeScanScreen', () => {
  it('scans once, warns about the user’s allergies and logs the food', async () => {
    api.importBarcode.mockResolvedValue(product({ allergyMatches: [{ allergy: 'Peanuts', level: 'may contain' }] }));
    await renderScreen();
    await waitFor(() => expect(mockScan).toBeDefined());
    mockScan!({ type: 'ean13', data: '4006381333931' });
    mockScan?.({ type: 'ean13', data: '4006381333931' }); // repeated frames are ignored

    expect(await screen.findByText('Allergy warning')).toBeTruthy();
    // Once in the warning, once in the product's own allergen details.
    expect(screen.getAllByText('May contain: Peanuts')).toHaveLength(2);
    expect(api.importBarcode).toHaveBeenCalledTimes(1);
    expect(screen.getByText(/Open Food Facts contributors/)).toBeTruthy();

    await fireEvent.press(screen.getByRole('button', { name: 'Log this food' }));
    expect(mockNavigation.replace).toHaveBeenCalledWith('FoodDetail', { foodId: 'f1', mealType: 'Lunch', date: '2026-12-05' });
  });

  it('says when allergen information is missing instead of implying it is safe', async () => {
    api.importBarcode.mockResolvedValue(product({ allergens: null, mayContain: null, allergenInfoMissing: true }));
    await renderScreen();
    await fireEvent.changeText(screen.getByLabelText('Barcode number'), '4006381333931');
    await fireEvent.press(screen.getByRole('button', { name: 'Look up' }));
    expect(await screen.findByText(/No allergen information is listed/)).toBeTruthy();
  });

  it('offers to add an unknown product from its label', async () => {
    api.importBarcode.mockRejectedValue(httpError(404, "This product isn't in Open Food Facts yet."));
    await renderScreen();
    await fireEvent.changeText(screen.getByLabelText('Barcode number'), '96385074');
    await fireEvent.press(screen.getByRole('button', { name: 'Look up' }));
    await fireEvent.press(await screen.findByRole('button', { name: 'Add it from the label' }));
    expect(mockNavigation.replace).toHaveBeenCalledWith('AddFood', { mealType: 'Lunch', date: '2026-12-05' });
  });

  it('asks for camera permission and points to settings once it was refused', async () => {
    mockPermission = { granted: false, canAskAgain: true };
    const first = await renderScreen();
    await fireEvent.press(screen.getByRole('button', { name: 'Allow camera' }));
    expect(mockRequest).toHaveBeenCalled();
    await first.unmount();

    mockPermission = { granted: false, canAskAgain: false };
    await renderScreen();
    expect(screen.getByRole('button', { name: 'Open settings' })).toBeTruthy();
    expect(screen.queryByTestId('camera')).toBeNull();
  });

  it('accepts only product barcode lengths', () => {
    expect(looksLikeBarcode('4006381333931')).toBe(true);
    expect(looksLikeBarcode('036000291452')).toBe(true);
    expect(looksLikeBarcode('96385074')).toBe(true);
    expect(looksLikeBarcode('12345')).toBe(false);
    expect(looksLikeBarcode('abc12345')).toBe(false);
  });
});
