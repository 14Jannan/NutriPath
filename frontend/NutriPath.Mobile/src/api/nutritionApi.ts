import { apiClient } from './client';
import { todayIso } from '@/utils/date';

// These shapes mirror the C# responses exactly — DailyNutritionResponse
// (DTOs/NutritionDtos.cs) and WeeklyScoreResponse (DTOs/WeeklyScoreDtos.cs).

// Matches the C# MealType enum names, which /api/meals/daily returns as strings.
export const MEAL_TYPES = ['Breakfast', 'Lunch', 'Dinner', 'Snack'] as const;

export interface MacroProgress {
  label: string;
  current: number;
  target: number;
}

export interface DailyNutrition {
  targetCalories: number;
  eatenCalories: number;
  remainingCalories: number;
  macros: MacroProgress[];
}

export interface ScoreComponent {
  key: string;
  label: string;
  status: string;
  percent: number;
  note: string;
  tone: 'good' | 'neutral' | 'warn';
  // Some logged items had no value for this nutrient: the average is a lower bound.
  lowConfidence?: boolean;
  // Too little data: left out of the overall score.
  excluded?: boolean;
  // Share (0-100) of logged items with a value for this nutrient.
  coverage?: number;
}

export interface WeeklyScore {
  overall: number;
  // Oldest first, ending with today.
  dailyScores: number[];
  components: ScoreComponent[];
  // The overall split into its parts (null before anything is logged).
  quality?: number | null;
  consistency?: number | null;
  // Share of logged items with every value the score uses.
  completeness?: number | null;
  rulesVersion?: string;
  notes?: string[] | null;
}

export async function getDailyNutrition(date: string = todayIso()): Promise<DailyNutrition> {
  const res = await apiClient.get<DailyNutrition>('/api/nutrition/daily', { params: { date } });
  return res.data;
}

// The 7 days ending on `date`.
export async function getWeeklyScore(date: string = todayIso()): Promise<WeeklyScore> {
  const res = await apiClient.get<WeeklyScore>('/api/nutrition/weekly-score', { params: { date } });
  return res.data;
}
