import React, { useEffect, useMemo, useRef, useState } from 'react';
import {
  View,
  Text,
  StyleSheet,
  ScrollView,
  Pressable,
  TextInput,
  Modal,
  FlatList,
  ActivityIndicator,
} from 'react-native';
import { SafeAreaView } from 'react-native-safe-area-context';
import { useNavigation, useRoute, RouteProp } from '@react-navigation/native';
import { NativeStackNavigationProp } from '@react-navigation/native-stack';
import { MaterialCommunityIcons } from '@expo/vector-icons';
import { isAxiosError } from 'axios';
import { Card } from '@/components/Card';
import { Button } from '@/components/Button';
import { NutrientTable } from '@/components/NutrientTable';
import { LogStackParamList } from '@/navigation/LogStackNavigator';
import {
  analyzeRecipe,
  createRecipe,
  getRecipe,
  updateRecipe,
  RecipeAnalysis,
  RecipeInput,
  RECIPE_UNITS,
} from '@/api/recipesApi';
import { searchFoods, FoodSearchResult } from '@/api/foodsApi';
import { describeApiError } from '@/api/client';
import { showAlert } from '@/utils/alert';
import { todayIso } from '@/utils/date';
import { colors, typography, spacing, radii } from '@/theme';

export interface IngredientDraft {
  key: string;
  foodId: string | null;
  foodName: string | null;
  name: string;
  quantity: string;
  unit: string;
  state: 'unknown' | 'raw' | 'cooked';
  measuredQuantity: string;
  measuredUnit: 'g' | 'ml';
}

const STATES: IngredientDraft['state'][] = ['unknown', 'raw', 'cooked'];
let nextKey = 0;
const newKey = () => `ing-${nextKey++}`;

/** Parses a user-typed positive number ("1,5" allowed); null when blank or invalid. */
export function parseAmount(text: string): number | null {
  const n = Number(text.trim().replace(',', '.'));
  return text.trim() !== '' && Number.isFinite(n) && n > 0 ? n : null;
}

/** The request for the drafts, or null while a required field is still missing. */
export function buildRecipeInput(
  name: string,
  servings: string,
  cooked: string,
  drafts: IngredientDraft[],
  expectedVersion?: number,
  source: 'manual' | 'ai-assisted' = 'manual'
): RecipeInput | null {
  const s = parseAmount(servings);
  const c = cooked.trim() === '' ? null : parseAmount(cooked);
  if (!name.trim() || s === null || (cooked.trim() !== '' && c === null) || drafts.length === 0) return null;
  const ingredients = [];
  for (const d of drafts) {
    const q = parseAmount(d.quantity);
    if (q === null || !d.name.trim()) return null;
    const mq = parseAmount(d.measuredQuantity);
    ingredients.push({
      foodId: d.foodId,
      name: d.name.trim(),
      quantity: q,
      unit: d.unit,
      state: d.state,
      measuredQuantity: mq,
      measuredUnit: mq === null ? null : d.measuredUnit,
    });
  }
  return { name: name.trim(), servings: s, finalCookedWeightGrams: c, ingredients, expectedVersion, source };
}

export function RecipeEditorScreen() {
  const navigation = useNavigation<NativeStackNavigationProp<LogStackParamList>>();
  const { recipeId, mealType, date, draft, scanned } = useRoute<RouteProp<LogStackParamList, 'RecipeEditor'>>().params ?? {};

  // Editing keeps the recipe's origin: one whose ingredients came from AI stays marked as such.
  const [recipeSource, setRecipeSource] = useState<'manual' | 'ai-assisted'>('manual');
  // An AI draft pre-fills the form; nothing is saved until the user reviews it and taps Save.
  const [name, setName] = useState(draft?.name ?? '');
  const [servings, setServings] = useState(draft?.servings ?? '1');
  const [cooked, setCooked] = useState(draft?.cooked ?? '');
  const [drafts, setDrafts] = useState<IngredientDraft[]>(() => (draft?.ingredients ?? []).map((d) => ({ ...d, key: newKey() })));
  const source = draft ? 'ai-assisted' : recipeSource;
  const [version, setVersion] = useState<number | undefined>(undefined);
  const [loading, setLoading] = useState(!!recipeId);
  const [analysis, setAnalysis] = useState<RecipeAnalysis | null>(null);
  const [analyzing, setAnalyzing] = useState(false);
  const [previewError, setPreviewError] = useState<string | null>(null);
  const [saving, setSaving] = useState(false);
  const [pickerFor, setPickerFor] = useState<string | null>(null); // draft key, or 'new'

  // Only sets state from the promise, so it can run from an effect.
  function fetchRecipe(id: string) {
    return getRecipe(id)
      .then((r) => {
        setName(r.name);
        setServings(String(r.servings));
        setCooked(r.finalCookedWeightGrams != null ? String(r.finalCookedWeightGrams) : '');
        setVersion(r.version);
        setRecipeSource(r.source === 'ai-assisted' ? 'ai-assisted' : 'manual');
        setDrafts(
          r.ingredients.map((i, index) => ({
            key: newKey(),
            foodId: i.foodId,
            foodName: r.analysis.ingredients[index]?.foodName ?? null,
            name: i.name,
            quantity: String(i.quantity),
            unit: i.unit,
            state: (i.state as IngredientDraft['state']) ?? 'unknown',
            measuredQuantity: i.measuredQuantity != null ? String(i.measuredQuantity) : '',
            measuredUnit: i.measuredUnit === 'ml' ? 'ml' : 'g',
          }))
        );
        setAnalysis(r.analysis);
      })
      .catch((e) => {
        showAlert('Could not open the recipe', describeApiError(e));
        navigation.goBack();
      })
      .finally(() => setLoading(false));
  }

  function reload(id: string) {
    setLoading(true);
    void fetchRecipe(id);
  }

  useEffect(() => {
    if (recipeId) void fetchRecipe(recipeId);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [recipeId]);

  const input = useMemo(
    () => buildRecipeInput(name, servings, cooked, drafts, version, source),
    [name, servings, cooked, drafts, version, source]
  );

  // Live preview: the backend calculates; recalculated shortly after the last edit.
  const request = useRef(0);
  useEffect(() => {
    if (!input || loading) return;
    const id = ++request.current;
    const timer = setTimeout(() => {
      setAnalyzing(true);
      analyzeRecipe(input)
        .then((a) => {
          if (id !== request.current) return;
          setAnalysis(a);
          setPreviewError(null);
        })
        .catch((e) => id === request.current && setPreviewError(describeApiError(e)))
        .finally(() => id === request.current && setAnalyzing(false));
    }, 600);
    return () => clearTimeout(timer);
  }, [input, loading]);

  // A product scanned from here comes back as a param: add it once per scan (set during render, not in an effect).
  const [handledScan, setHandledScan] = useState<number | null>(null);
  if (scanned && scanned.nonce !== handledScan) {
    setHandledScan(scanned.nonce);
    setDrafts((list) => [
      ...list,
      {
        key: newKey(),
        foodId: scanned.foodId,
        foodName: scanned.name,
        name: scanned.name,
        quantity: '',
        unit: scanned.basis,
        state: 'unknown',
        measuredQuantity: '',
        measuredUnit: 'g',
      },
    ]);
  }

  const update = (key: string, patch: Partial<IngredientDraft>) =>
    setDrafts((list) => list.map((d) => (d.key === key ? { ...d, ...patch } : d)));
  const remove = (key: string) => setDrafts((list) => list.filter((d) => d.key !== key));

  function choose(food: FoodSearchResult | null, typedName: string) {
    if (pickerFor === 'new') {
      setDrafts((list) => [
        ...list,
        {
          key: newKey(),
          foodId: food?.id ?? null,
          foodName: food?.name ?? null,
          name: typedName || food?.name || '',
          quantity: '',
          unit: food?.basis === 'ml' ? 'ml' : 'g',
          state: 'unknown',
          measuredQuantity: '',
          measuredUnit: 'g',
        },
      ]);
    } else if (pickerFor) {
      update(pickerFor, { foodId: food?.id ?? null, foodName: food?.name ?? null, measuredQuantity: '' });
    }
    setPickerFor(null);
  }

  async function save() {
    if (!input) return;
    setSaving(true);
    try {
      const saved = recipeId ? await updateRecipe(recipeId, input) : await createRecipe(input);
      showAlert('Recipe saved', `${saved.name}, version ${saved.version}`, 'success');
      navigation.replace('RecipeDetail', { recipeId: saved.id, mealType, date });
    } catch (e) {
      if (isAxiosError(e) && e.response?.status === 409 && recipeId) {
        showAlert('Changed elsewhere', 'This recipe was saved from another device. Its latest version has been loaded; re-apply your change.');
        reload(recipeId);
      } else {
        showAlert('Could not save the recipe', describeApiError(e));
      }
    } finally {
      setSaving(false);
    }
  }

  if (loading)
    return (
      <SafeAreaView style={[styles.screen, { justifyContent: 'center' }]}>
        <ActivityIndicator color={colors.primary} />
      </SafeAreaView>
    );

  const results = analysis?.ingredients ?? [];

  return (
    <SafeAreaView style={styles.screen} edges={['top']}>
      <ScrollView contentContainerStyle={styles.content} keyboardShouldPersistTaps="handled">
        <View style={styles.header}>
          <Pressable onPress={() => navigation.goBack()} hitSlop={8} accessibilityLabel="Back">
            <MaterialCommunityIcons name="arrow-left" size={24} color={colors.onSurface} />
          </Pressable>
          <Text style={styles.title}>{recipeId ? 'Edit recipe' : 'New recipe'}</Text>
        </View>

        <Text style={styles.label}>Recipe name</Text>
        <TextInput value={name} onChangeText={setName} style={styles.input} placeholder="e.g. Chicken curry" placeholderTextColor={colors.outline} accessibilityLabel="Recipe name" maxLength={120} />

        <View style={styles.pair}>
          <View style={{ flex: 1 }}>
            <Text style={styles.label}>Servings it makes</Text>
            <TextInput value={servings} onChangeText={setServings} style={styles.input} keyboardType="decimal-pad" accessibilityLabel="Servings" />
          </View>
          <View style={{ flex: 1 }}>
            <Text style={styles.label}>Cooked weight (g)</Text>
            <TextInput value={cooked} onChangeText={setCooked} style={styles.input} keyboardType="decimal-pad" placeholder="Optional" placeholderTextColor={colors.outline} accessibilityLabel="Final cooked weight in grams" />
          </View>
        </View>
        <Text style={styles.hint}>Weigh the finished dish to get per-100 g values and log by weight.</Text>

        <Text style={styles.section}>Ingredients</Text>
        {drafts.map((d, index) => {
          const result = results[index];
          return (
            <Card key={d.key} style={{ marginBottom: spacing.xs }}>
              <View style={styles.ingHeader}>
                <View style={{ flex: 1 }}>
                  <TextInput value={d.name} onChangeText={(t) => update(d.key, { name: t })} style={styles.ingName} accessibilityLabel={`Ingredient ${index + 1} name`} maxLength={120} />
                  <Pressable onPress={() => setPickerFor(d.key)} accessibilityLabel={`Choose the food for ${d.name}`}>
                    <Text style={[styles.match, !d.foodId && { color: colors.error }]}>
                      {d.foodName ? `Matched: ${d.foodName}` : 'Not matched: tap to choose a food'}
                    </Text>
                  </Pressable>
                </View>
                <Pressable onPress={() => remove(d.key)} hitSlop={8} accessibilityLabel={`Remove ${d.name}`}>
                  <MaterialCommunityIcons name="close" size={18} color={colors.outline} />
                </Pressable>
              </View>

              <View style={styles.pair}>
                <TextInput value={d.quantity} onChangeText={(t) => update(d.key, { quantity: t })} style={[styles.input, { width: 90 }]} keyboardType="decimal-pad" placeholder="Qty" placeholderTextColor={colors.outline} accessibilityLabel={`Quantity of ${d.name}`} />
                <ScrollView horizontal showsHorizontalScrollIndicator={false} contentContainerStyle={{ gap: 6, alignItems: 'center' }}>
                  {RECIPE_UNITS.map((u) => (
                    <Pressable key={u} onPress={() => update(d.key, { unit: u })} style={[styles.pill, d.unit === u && styles.pillOn]} accessibilityLabel={`Unit ${u}`}>
                      <Text style={[styles.pillText, d.unit === u && styles.pillTextOn]}>{u}</Text>
                    </Pressable>
                  ))}
                </ScrollView>
              </View>

              <View style={[styles.pair, { marginTop: 6 }]}>
                <Text style={styles.hint}>Weighed</Text>
                {STATES.map((s) => (
                  <Pressable key={s} onPress={() => update(d.key, { state: s })} style={[styles.pill, d.state === s && styles.pillOn]} accessibilityLabel={`Weighed ${s}`}>
                    <Text style={[styles.pillText, d.state === s && styles.pillTextOn]}>{s === 'unknown' ? 'not sure' : s}</Text>
                  </Pressable>
                ))}
              </View>

              {result?.status === 'NeedsMeasurement' || d.measuredQuantity ? (
                <View style={styles.measure}>
                  {result?.question && <Text style={styles.question}>{result.question}</Text>}
                  <View style={styles.pair}>
                    <TextInput value={d.measuredQuantity} onChangeText={(t) => update(d.key, { measuredQuantity: t })} style={[styles.input, { width: 90 }]} keyboardType="decimal-pad" placeholder="Amount" placeholderTextColor={colors.outline} accessibilityLabel={`Measured amount of ${d.name}`} />
                    {(['g', 'ml'] as const).map((u) => (
                      <Pressable key={u} onPress={() => update(d.key, { measuredUnit: u })} style={[styles.pill, d.measuredUnit === u && styles.pillOn]}>
                        <Text style={[styles.pillText, d.measuredUnit === u && styles.pillTextOn]}>{u}</Text>
                      </Pressable>
                    ))}
                  </View>
                </View>
              ) : null}

              {result?.status === 'Calculated' && (
                <Text style={styles.hint}>
                  = {result.amount?.toFixed(1)} {result.basisUnit}
                  {result.conversionMethod && result.conversionMethod !== 'Direct' ? ` (${result.conversionSource ?? result.conversionMethod})` : ''}
                  {result.calories != null ? ` · ${Math.round(result.calories)} kcal` : ''}
                </Text>
              )}
              {result?.warnings.map((w) => (
                <Text key={w} style={styles.warning}>
                  {w}
                </Text>
              ))}
              {result?.allergyMatches.map((m) => (
                <Text key={m.allergy} style={styles.allergy}>
                  ⚠ {m.allergy} ({m.level})
                </Text>
              ))}
            </Card>
          );
        })}
        <View style={styles.pair}>
          <Pressable style={[styles.addButton, { flex: 1 }]} onPress={() => setPickerFor('new')} accessibilityRole="button">
            <MaterialCommunityIcons name="plus" size={16} color={colors.primary} />
            <Text style={styles.addText}>Add ingredient</Text>
          </Pressable>
          <Pressable
            style={[styles.addButton, { flex: 1 }]}
            onPress={() => navigation.navigate('BarcodeScan', { mealType: mealType ?? '', date: date ?? todayIso(), forRecipe: true })}
            accessibilityRole="button"
            accessibilityLabel="Scan a barcode for an ingredient"
          >
            <MaterialCommunityIcons name="barcode-scan" size={16} color={colors.primary} />
            <Text style={styles.addText}>Scan barcode</Text>
          </Pressable>
        </View>

        <Text style={styles.section}>Per serving {analyzing && <ActivityIndicator size="small" color={colors.primary} />}</Text>
        <Card>
          {previewError && <Text style={styles.warning}>{previewError}</Text>}
          {!input && <Text style={styles.hint}>Add a name, servings and at least one ingredient with a quantity to see the nutrition.</Text>}
          {analysis && input && (
            <>
              {analysis.completeness !== 'complete' && (
                <Text style={styles.warning}>
                  {analysis.completeness === 'incomplete'
                    ? 'Some ingredients are not matched or need a measured amount, so the totals are incomplete. You can save it, but not log it yet.'
                    : 'Some ingredients don\'t list every nutrient; those are shown as minimums.'}
                </Text>
              )}
              <NutrientTable values={analysis.perServing} />
              {analysis.allergyMatches.length > 0 && (
                <Text style={styles.allergy}>⚠ Contains your allergens: {analysis.allergyMatches.map((m) => m.allergy).join(', ')}</Text>
              )}
              {analysis.ingredientsWithoutAllergenInfo > 0 && (
                <Text style={styles.hint}>
                  {analysis.ingredientsWithoutAllergenInfo} ingredient(s) have no allergen information. Check them yourself.
                </Text>
              )}
              {analysis.warnings.map((w) => (
                <Text key={w} style={styles.warning}>
                  {w}
                </Text>
              ))}
            </>
          )}
        </Card>

        <Button label={saving ? 'Saving…' : 'Save recipe'} onPress={save} disabled={!input || saving} style={{ marginTop: spacing.md }} />
      </ScrollView>

      {/* Mounted only while open, so each search starts empty. */}
      {pickerFor !== null && <FoodPicker visible onClose={() => setPickerFor(null)} onChoose={choose} allowUnmatched={pickerFor === 'new'} />}
    </SafeAreaView>
  );
}

function FoodPicker({
  visible,
  onClose,
  onChoose,
  allowUnmatched,
}: {
  visible: boolean;
  onClose: () => void;
  onChoose: (food: FoodSearchResult | null, typedName: string) => void;
  allowUnmatched: boolean;
}) {
  const [query, setQuery] = useState('');
  const [results, setResults] = useState<FoodSearchResult[]>([]);
  const [busy, setBusy] = useState(false);

  useEffect(() => {
    const q = query.trim();
    if (q.length < 2) return;
    let cancelled = false;
    const timer = setTimeout(() => {
      setBusy(true);
      searchFoods(q)
        .then((r) => !cancelled && setResults(r))
        .catch(() => !cancelled && setResults([]))
        .finally(() => !cancelled && setBusy(false));
    }, 400);
    return () => {
      cancelled = true;
      clearTimeout(timer);
    };
  }, [query]);

  return (
    <Modal visible={visible} animationType="slide" onRequestClose={onClose}>
      <SafeAreaView style={styles.screen}>
        <View style={styles.header}>
          <Pressable onPress={onClose} hitSlop={8} accessibilityLabel="Close">
            <MaterialCommunityIcons name="close" size={24} color={colors.onSurface} />
          </Pressable>
          <TextInput autoFocus value={query} onChangeText={setQuery} placeholder="Search for the ingredient" placeholderTextColor={colors.outline} style={[styles.input, { flex: 1 }]} accessibilityLabel="Search for the ingredient" />
        </View>
        {busy && <ActivityIndicator color={colors.primary} />}
        <FlatList
          data={query.trim().length < 2 ? [] : results}
          keyExtractor={(f) => f.id}
          keyboardShouldPersistTaps="handled"
          contentContainerStyle={{ padding: spacing.margin }}
          ListFooterComponent={
            allowUnmatched && query.trim().length >= 2 ? (
              <Pressable onPress={() => onChoose(null, query.trim())} style={styles.pickRow}>
                <Text style={styles.match}>Add &quot;{query.trim()}&quot; without a match (the recipe stays incomplete until you match it)</Text>
              </Pressable>
            ) : undefined
          }
          renderItem={({ item }) => (
            <Pressable onPress={() => onChoose(item, '')} style={styles.pickRow} accessibilityRole="button">
              <Text style={styles.ingName}>{item.name}</Text>
              <Text style={styles.hint}>
                {Math.round(item.calories)} kcal per {item.servingSizeGrams} {item.basis ?? 'g'} · {item.sourceName}
              </Text>
            </Pressable>
          )}
        />
      </SafeAreaView>
    </Modal>
  );
}

const styles = StyleSheet.create({
  screen: { flex: 1, backgroundColor: colors.surface },
  content: { padding: spacing.margin, paddingBottom: spacing.xl },
  header: { flexDirection: 'row', alignItems: 'center', gap: spacing.sm, marginBottom: spacing.md, paddingHorizontal: 4 },
  title: { ...typography.headlineMd, color: colors.onSurface },
  label: { ...typography.labelMd, color: colors.onSurfaceVariant, marginBottom: 4, marginTop: spacing.xs },
  input: {
    ...typography.bodyMd,
    height: 44,
    paddingHorizontal: spacing.sm,
    borderRadius: radii.md,
    backgroundColor: colors.surfaceContainerLow,
    color: colors.onSurface,
  },
  pair: { flexDirection: 'row', alignItems: 'center', gap: spacing.xs },
  hint: { ...typography.bodySm, color: colors.onSurfaceVariant, marginTop: 4 },
  section: { ...typography.labelLg, color: colors.onSurface, marginTop: spacing.md, marginBottom: spacing.xs },
  ingHeader: { flexDirection: 'row', alignItems: 'flex-start', gap: spacing.xs, marginBottom: 6 },
  ingName: { ...typography.labelLg, color: colors.onSurface, padding: 0 },
  match: { ...typography.bodySm, color: colors.primary },
  pill: { paddingHorizontal: 10, paddingVertical: 6, borderRadius: radii.pill, backgroundColor: colors.surfaceContainer },
  pillOn: { backgroundColor: colors.primary },
  pillText: { ...typography.labelSm, color: colors.onSurface },
  pillTextOn: { color: colors.onPrimary },
  measure: { marginTop: 6, padding: spacing.xs, borderRadius: radii.md, backgroundColor: colors.amberSoft },
  question: { ...typography.bodySm, color: colors.onSurface, marginBottom: 4 },
  warning: { ...typography.bodySm, color: colors.amberCaution, marginTop: 4 },
  allergy: { ...typography.labelMd, color: colors.error, marginTop: 4 },
  addButton: {
    flexDirection: 'row',
    alignItems: 'center',
    justifyContent: 'center',
    gap: 6,
    paddingVertical: 10,
    borderRadius: radii.md,
    backgroundColor: colors.surfaceContainerLow,
  },
  addText: { ...typography.labelMd, color: colors.primary },
  pickRow: { paddingVertical: spacing.xs, borderBottomWidth: StyleSheet.hairlineWidth, borderBottomColor: colors.outline },
});
