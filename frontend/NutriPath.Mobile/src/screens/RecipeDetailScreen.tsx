import React, { useCallback, useEffect, useState } from 'react';
import { View, Text, StyleSheet, ScrollView, Pressable, TextInput, ActivityIndicator } from 'react-native';
import { SafeAreaView } from 'react-native-safe-area-context';
import { useFocusEffect, useNavigation, useRoute, RouteProp } from '@react-navigation/native';
import { NativeStackNavigationProp } from '@react-navigation/native-stack';
import { MaterialCommunityIcons } from '@expo/vector-icons';
import { Card } from '@/components/Card';
import { Button } from '@/components/Button';
import { NutrientTable } from '@/components/NutrientTable';
import { LogStackParamList } from '@/navigation/LogStackNavigator';
import {
  deleteRecipe,
  duplicateRecipe,
  getRecipe,
  getRecipePortion,
  logRecipe,
  RecipeDetail,
  RecipePortion,
} from '@/api/recipesApi';
import { describeApiError } from '@/api/client';
import { confirmAction, showAlert } from '@/utils/alert';
import { MEAL_WINDOWS } from '@/utils/mealWindows';
import { todayIso } from '@/utils/date';
import { parseAmount } from './RecipeEditorScreen';
import { COMPLETENESS_LABEL } from './RecipeListScreen';
import { colors, typography, spacing, radii } from '@/theme';

type View_ = 'serving' | '100g' | 'total';

export function RecipeDetailScreen() {
  const navigation = useNavigation<NativeStackNavigationProp<LogStackParamList>>();
  const params = useRoute<RouteProp<LogStackParamList, 'RecipeDetail'>>().params;
  const { recipeId } = params;
  const date = params.date ?? todayIso();

  const [recipe, setRecipe] = useState<RecipeDetail | null>(null);
  const [view, setView] = useState<View_>('serving');
  const [by, setBy] = useState<'servings' | 'grams'>('servings');
  const [amount, setAmount] = useState('1');
  const [fetchedPortion, setPortion] = useState<RecipePortion | null>(null);
  const [portionError, setPortionError] = useState<string | null>(null);
  const [mealType, setMealType] = useState(params.mealType ?? MEAL_WINDOWS[0].mealType);
  const [busy, setBusy] = useState(false);

  useFocusEffect(
    useCallback(() => {
      getRecipe(recipeId)
        .then(setRecipe)
        .catch((e) => {
          showAlert('Could not open the recipe', describeApiError(e));
          navigation.goBack();
        });
    }, [recipeId, navigation])
  );

  const value = parseAmount(amount);
  const canCalculate = !!recipe?.analysis.allIngredientsResolved && value !== null;
  useEffect(() => {
    if (!recipe || !canCalculate) return;
    let cancelled = false;
    const timer = setTimeout(() => {
      getRecipePortion(recipe.id, by === 'servings' ? { servings: value! } : { cookedGrams: value! })
        .then((p) => {
          if (!cancelled) {
            setPortion(p);
            setPortionError(null);
          }
        })
        .catch((e) => !cancelled && (setPortion(null), setPortionError(describeApiError(e))));
    }, 300);
    return () => {
      cancelled = true;
      clearTimeout(timer);
    };
  }, [recipe, by, value, canCalculate]);

  if (!recipe)
    return (
      <SafeAreaView style={[styles.screen, { justifyContent: 'center' }]}>
        <ActivityIndicator color={colors.primary} />
      </SafeAreaView>
    );

  // A stale portion isn't shown once the amount is cleared or invalid.
  const portion = canCalculate ? fetchedPortion : null;
  const a = recipe.analysis;
  const status = COMPLETENESS_LABEL[a.completeness];
  const shown = view === 'serving' ? a.perServing : view === '100g' ? a.per100g : a.total;
  const byWeight = recipe.finalCookedWeightGrams != null;

  async function log() {
    if (!recipe || value === null) return;
    setBusy(true);
    try {
      const item = await logRecipe(recipe.id, mealType, by === 'servings' ? { servings: value } : { cookedGrams: value }, date);
      showAlert('Logged', `${recipe.name}: ${Math.round(item.calories)} kcal to ${mealType}`, 'success');
      navigation.navigate('LogHome');
    } catch (e) {
      showAlert('Could not log it', describeApiError(e));
    } finally {
      setBusy(false);
    }
  }

  async function duplicate() {
    if (!recipe) return;
    try {
      const copy = await duplicateRecipe(recipe.id);
      navigation.replace('RecipeEditor', { recipeId: copy.id, mealType: params.mealType, date: params.date });
    } catch (e) {
      showAlert('Could not copy the recipe', describeApiError(e));
    }
  }

  function remove() {
    if (!recipe) return;
    confirmAction(
      'Delete this recipe?',
      'Meals you already logged keep their values.',
      'Delete',
      async () => {
        try {
          await deleteRecipe(recipe.id);
          showAlert('Recipe deleted', recipe.name, 'success');
          navigation.goBack();
        } catch (e) {
          showAlert('Could not delete the recipe', describeApiError(e));
        }
      },
      true
    );
  }

  return (
    <SafeAreaView style={styles.screen} edges={['top']}>
      <ScrollView contentContainerStyle={styles.content} keyboardShouldPersistTaps="handled">
        <View style={styles.header}>
          <Pressable onPress={() => navigation.goBack()} hitSlop={8} accessibilityLabel="Back">
            <MaterialCommunityIcons name="arrow-left" size={24} color={colors.onSurface} />
          </Pressable>
          <Text style={styles.title} numberOfLines={2}>
            {recipe.name}
          </Text>
          <Pressable onPress={() => navigation.navigate('RecipeEditor', { recipeId: recipe.id, mealType: params.mealType, date: params.date })} hitSlop={8} accessibilityLabel="Edit recipe">
            <MaterialCommunityIcons name="pencil-outline" size={22} color={colors.onSurface} />
          </Pressable>
        </View>
        <Text style={styles.meta}>
          {recipe.servings} servings{byWeight ? ` · ${recipe.finalCookedWeightGrams} g cooked` : ''} · version {recipe.version}
          {recipe.source === 'ai-assisted' ? ' · ingredients from AI, confirmed by you' : ''}
        </Text>
        <Text style={[styles.meta, { color: status.color }]}>{status.text}</Text>

        {a.allergyMatches.length > 0 && (
          <Card style={styles.alert}>
            <Text style={styles.alertText}>⚠ Contains your allergens: {a.allergyMatches.map((m) => `${m.allergy} (${m.level})`).join(', ')}</Text>
          </Card>
        )}

        <View style={styles.tabs}>
          {(['serving', '100g', 'total'] as View_[]).map((v) => (
            <Pressable
              key={v}
              onPress={() => setView(v)}
              disabled={v === '100g' && !a.per100g}
              style={[styles.tab, view === v && styles.tabOn, v === '100g' && !a.per100g && { opacity: 0.4 }]}
              accessibilityLabel={v === 'serving' ? 'Per serving' : v === '100g' ? 'Per 100 grams' : 'Whole recipe'}
            >
              <Text style={[styles.tabText, view === v && styles.tabTextOn]}>{v === 'serving' ? 'Per serving' : v === '100g' ? 'Per 100 g' : 'Whole recipe'}</Text>
            </Pressable>
          ))}
        </View>
        <Card>
          {shown ? <NutrientTable values={shown} /> : <Text style={styles.meta}>Add the cooked weight to see per-100 g values.</Text>}
        </Card>

        <Text style={styles.section}>Log a portion</Text>
        <Card>
          {!a.allIngredientsResolved ? (
            <Text style={styles.warning}>Some ingredients are not matched or need a measured amount. Edit the recipe to finish them before logging.</Text>
          ) : (
            <>
              <View style={styles.tabs}>
                <Pressable onPress={() => { setBy('servings'); setAmount('1'); }} style={[styles.tab, by === 'servings' && styles.tabOn]}>
                  <Text style={[styles.tabText, by === 'servings' && styles.tabTextOn]}>Servings</Text>
                </Pressable>
                <Pressable
                  onPress={() => { setBy('grams'); setAmount(''); }}
                  disabled={!byWeight}
                  style={[styles.tab, by === 'grams' && styles.tabOn, !byWeight && { opacity: 0.4 }]}
                >
                  <Text style={[styles.tabText, by === 'grams' && styles.tabTextOn]}>Weighed (g)</Text>
                </Pressable>
              </View>
              {!byWeight && <Text style={styles.meta}>Add the cooked weight to the recipe to log a weighed portion.</Text>}
              <TextInput
                value={amount}
                onChangeText={setAmount}
                keyboardType="decimal-pad"
                style={styles.input}
                placeholder={by === 'servings' ? 'e.g. 1.5' : 'e.g. 250'}
                placeholderTextColor={colors.outline}
                accessibilityLabel={by === 'servings' ? 'Servings eaten' : 'Grams eaten'}
              />
              {portionError && <Text style={styles.warning}>{portionError}</Text>}
              {portion && <NutrientTable values={portion.nutrients} keys={['calories', 'protein', 'carbs', 'fat']} />}

              <View style={[styles.tabs, { marginTop: spacing.sm }]}>
                {MEAL_WINDOWS.map((w) => (
                  <Pressable key={w.mealType} onPress={() => setMealType(w.mealType)} style={[styles.tab, mealType === w.mealType && styles.tabOn]}>
                    <Text style={[styles.tabText, mealType === w.mealType && styles.tabTextOn]}>{w.mealType}</Text>
                  </Pressable>
                ))}
              </View>
              <Button label={busy ? 'Logging…' : `Log to ${mealType}`} onPress={log} disabled={busy || !portion} style={{ marginTop: spacing.sm }} />
            </>
          )}
        </Card>

        <Text style={styles.section}>Ingredients</Text>
        <Card>
          {a.ingredients.map((i) => (
            <View key={i.position} style={styles.ingRow}>
              <View style={{ flex: 1 }}>
                <Text style={styles.ingName}>
                  {i.quantity} {i.unit} {i.name}
                  {i.state !== 'unknown' ? ` (${i.state})` : ''}
                </Text>
                <Text style={styles.meta}>
                  {i.status === 'Calculated'
                    ? `${i.foodName} · ${i.amount} ${i.basisUnit}${i.calories != null ? ` · ${Math.round(i.calories)} kcal` : ''}`
                    : i.status === 'Unmatched'
                      ? 'Not matched to a food'
                      : i.question ?? 'Needs a measured amount'}
                </Text>
                {i.source && <Text style={styles.meta}>Source: {i.source}</Text>}
                {i.warnings.map((w) => (
                  <Text key={w} style={styles.warning}>
                    {w}
                  </Text>
                ))}
              </View>
            </View>
          ))}
        </Card>

        {(a.warnings.length > 0 || a.assumptions.length > 0) && (
          <>
            <Text style={styles.section}>How this was calculated</Text>
            <Card>
              {a.warnings.map((w) => (
                <Text key={w} style={styles.warning}>
                  {w}
                </Text>
              ))}
              {a.assumptions.map((w) => (
                <Text key={w} style={styles.meta}>
                  • {w}
                </Text>
              ))}
              {a.ingredientsWithoutAllergenInfo > 0 && (
                <Text style={styles.meta}>• {a.ingredientsWithoutAllergenInfo} ingredient(s) have no allergen information to check.</Text>
              )}
            </Card>
          </>
        )}

        <View style={[styles.tabs, { marginTop: spacing.md }]}>
          <Button label="Duplicate" variant="secondary" onPress={duplicate} style={{ flex: 1 }} />
          <Button label="Delete" variant="danger" onPress={remove} style={{ flex: 1 }} />
        </View>
      </ScrollView>
    </SafeAreaView>
  );
}

const styles = StyleSheet.create({
  screen: { flex: 1, backgroundColor: colors.surface },
  content: { padding: spacing.margin, paddingBottom: spacing.xl },
  header: { flexDirection: 'row', alignItems: 'center', gap: spacing.sm, marginBottom: 4 },
  title: { ...typography.headlineMd, color: colors.onSurface, flex: 1 },
  meta: { ...typography.bodySm, color: colors.onSurfaceVariant, marginTop: 2 },
  section: { ...typography.labelLg, color: colors.onSurface, marginTop: spacing.md, marginBottom: spacing.xs },
  alert: { marginTop: spacing.sm, backgroundColor: colors.amberSoft },
  alertText: { ...typography.labelMd, color: colors.error },
  tabs: { flexDirection: 'row', flexWrap: 'wrap', gap: 6, marginVertical: spacing.xs },
  tab: { paddingHorizontal: 12, paddingVertical: 6, borderRadius: radii.pill, backgroundColor: colors.surfaceContainer },
  tabOn: { backgroundColor: colors.primary },
  tabText: { ...typography.labelMd, color: colors.onSurface },
  tabTextOn: { color: colors.onPrimary },
  input: {
    ...typography.bodyMd,
    height: 44,
    paddingHorizontal: spacing.sm,
    borderRadius: radii.md,
    backgroundColor: colors.surfaceContainerLow,
    color: colors.onSurface,
    marginVertical: spacing.xs,
  },
  warning: { ...typography.bodySm, color: colors.amberCaution, marginTop: 4 },
  ingRow: { paddingVertical: 6, borderBottomWidth: StyleSheet.hairlineWidth, borderBottomColor: colors.surfaceContainer },
  ingName: { ...typography.bodyMd, color: colors.onSurface },
});
