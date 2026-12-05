import React from 'react';
import { describe, expect, it, jest } from '@jest/globals';
import { render, screen } from '@testing-library/react-native';
import { SafeAreaProvider } from 'react-native-safe-area-context';
import * as nutritionApi from '@/api/nutritionApi';
import { WeeklyScoreScreen } from '@/screens/WeeklyScoreScreen';

jest.setTimeout(30000); // the first render loads the icon library

jest.mock('@react-navigation/native', () => {
  const { useEffect } = jest.requireActual('react') as typeof React;
  return { useFocusEffect: (effect: () => void) => useEffect(effect, [effect]) };
});
jest.mock('@/api/nutritionApi', () => ({ getWeeklyScore: jest.fn() }));

const metrics = { frame: { x: 0, y: 0, width: 390, height: 844 }, insets: { top: 47, left: 0, right: 0, bottom: 34 } };

describe('WeeklyScoreScreen', () => {
  it('shows the score parts, marks estimates and leaves out components without enough data', async () => {
    jest.mocked(nutritionApi.getWeeklyScore).mockResolvedValue({
      overall: 88,
      dailyScores: [0, 0, 80, 90, 85, 88, 90],
      components: [
        { key: 'calories', label: 'Calories', status: 'On track', percent: 100, note: 'Averaged 2000 kcal/day', tone: 'good' },
        { key: 'sodium', label: 'Sodium', status: 'On track', percent: 100, note: 'Averaged 900mg/day', tone: 'good', lowConfidence: true, coverage: 75 },
        { key: 'fibre', label: 'Fibre', status: 'Not enough data', percent: 0, note: 'Only 1 of 9 logged items listed fibre', tone: 'neutral', excluded: true, lowConfidence: true, coverage: 11 },
      ],
      quality: 90,
      consistency: 71,
      completeness: 60,
      rulesVersion: 'weekly-2026.12-v2',
      notes: ['Fibre was left out of the score: most logged items had no value for it.'],
    });
    await render(
      <SafeAreaProvider initialMetrics={metrics}>
        <WeeklyScoreScreen />
      </SafeAreaProvider>
    );

    expect(await screen.findByText('Data complete')).toBeTruthy();
    expect(screen.getByText('60%')).toBeTruthy();
    expect(screen.getByText('Sodium · estimate')).toBeTruthy();
    expect(screen.getByText('Not enough data')).toBeTruthy();
    expect(screen.getByText('Target Met: 2/2')).toBeTruthy();
    expect(screen.getByText(/Fibre was left out/)).toBeTruthy();
  });
});
