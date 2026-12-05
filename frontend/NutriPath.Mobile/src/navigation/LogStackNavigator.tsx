import React from 'react';
import { createNativeStackNavigator } from '@react-navigation/native-stack';
import { LogScreen } from '@/screens/LogScreen';
import { FoodSearchScreen } from '@/screens/FoodSearchScreen';
import { FoodDetailScreen } from '@/screens/FoodDetailScreen';
import { AddFoodScreen } from '@/screens/AddFoodScreen';
import { BarcodeScanScreen } from '@/screens/BarcodeScanScreen';
import { AddEntryScreen } from '@/screens/AddEntryScreen';
import { RecipeListScreen } from '@/screens/RecipeListScreen';
import { RecipeEditorScreen } from '@/screens/RecipeEditorScreen';
import { RecipeDetailScreen } from '@/screens/RecipeDetailScreen';
import { RecipeFromTextScreen } from '@/screens/RecipeFromTextScreen';
import { LabelScanScreen } from '@/screens/LabelScanScreen';
import type { IngredientDraft } from '@/screens/RecipeEditorScreen';

/** Label values for the AddFood form, per 100 g or 100 mL. */
export interface LabelPrefill {
  calories?: number | null;
  proteinGrams?: number | null;
  carbsGrams?: number | null;
  fatGrams?: number | null;
  fiberGrams?: number | null;
  sugarGrams?: number | null;
  sodiumMilligrams?: number | null;
  saturatedFatGrams?: number | null;
  transFatGrams?: number | null;
  addedSugarGrams?: number | null;
  basis?: 'g' | 'ml' | null;
  servingAmount?: number | null;
  servingLabel?: string | null;
}

/** A product scanned from the recipe builder; `nonce` makes each scan distinct. */
export interface ScannedIngredient {
  foodId: string;
  name: string;
  basis: 'g' | 'ml';
  nonce: number;
}

/** Form values for the recipe builder, from an AI draft the user is about to review. */
export interface RecipeDraftSeed {
  name: string;
  servings: string;
  cooked: string;
  ingredients: Omit<IngredientDraft, 'key'>[];
}

export type LogStackParamList = {
  LogHome: undefined;
  // `date` is the local yyyy-MM-dd day being logged into, chosen on LogHome.
  FoodSearch: { mealType: string; date: string };
  FoodDetail: { foodId: string; mealType: string; date: string };
  // Adds a food the catalog doesn't have (`name` pre-fills from the
  // search), or edits one of the user's own foods when `foodId` is set.
  AddFood: { mealType: string; date: string; name?: string; foodId?: string; prefill?: LabelPrefill };
  // Read a nutrition label (photo when OCR is configured, or pasted text) into the AddFood form.
  LabelScan: { mealType: string; date: string };
  // Scan a packaged product's barcode, check it against the user's allergies, then log it.
  // forRecipe: the scanned product is added to the recipe being built instead of logged.
  BarcodeScan: { mealType: string; date: string; forRecipe?: boolean };
  // Every way to add to a meal (search, scan, own food, recipes) plus recently logged items.
  AddEntry: { mealType: string; date: string };
  // Saved recipes. mealType/date are set when opened to log into a meal.
  RecipeList: { mealType?: string; date?: string } | undefined;
  // New recipe, or edit one when recipeId is set. `draft` pre-fills it from AI recipe analysis.
  RecipeEditor:
    | { recipeId?: string; mealType?: string; date?: string; draft?: RecipeDraftSeed; scanned?: ScannedIngredient }
    | undefined;
  // Describe a recipe in your own words; AI lists the ingredients for you to review.
  RecipeFromText: { mealType?: string; date?: string } | undefined;
  RecipeDetail: { recipeId: string; mealType?: string; date?: string };
};

const Stack = createNativeStackNavigator<LogStackParamList>();

export function LogStackNavigator() {
  return (
    <Stack.Navigator screenOptions={{ headerShown: false }}>
      <Stack.Screen name="LogHome" component={LogScreen} />
      <Stack.Screen name="FoodSearch" component={FoodSearchScreen} />
      <Stack.Screen name="FoodDetail" component={FoodDetailScreen} />
      <Stack.Screen name="AddFood" component={AddFoodScreen} />
      <Stack.Screen name="BarcodeScan" component={BarcodeScanScreen} />
      <Stack.Screen name="AddEntry" component={AddEntryScreen} />
      <Stack.Screen name="RecipeList" component={RecipeListScreen} />
      <Stack.Screen name="RecipeEditor" component={RecipeEditorScreen} />
      <Stack.Screen name="RecipeDetail" component={RecipeDetailScreen} />
      <Stack.Screen name="RecipeFromText" component={RecipeFromTextScreen} />
      <Stack.Screen name="LabelScan" component={LabelScanScreen} />
    </Stack.Navigator>
  );
}
