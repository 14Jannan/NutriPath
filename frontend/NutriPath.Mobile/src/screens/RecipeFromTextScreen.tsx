import React, { useState } from 'react';
import { View, Text, StyleSheet, ScrollView, Pressable, TextInput, ActivityIndicator } from 'react-native';
import { SafeAreaView } from 'react-native-safe-area-context';
import { useNavigation, useRoute, RouteProp } from '@react-navigation/native';
import { NativeStackNavigationProp } from '@react-navigation/native-stack';
import { MaterialCommunityIcons } from '@expo/vector-icons';
import { Card } from '@/components/Card';
import { Button } from '@/components/Button';
import { LogStackParamList, RecipeDraftSeed } from '@/navigation/LogStackNavigator';
import { extractRecipe, RecipeExtraction } from '@/api/recipesApi';
import { describeApiError } from '@/api/client';
import { colors, typography, spacing, radii } from '@/theme';

const LANGUAGES = [
  { code: 'auto', label: 'Auto' },
  { code: 'en', label: 'English' },
  { code: 'ta', label: 'தமிழ்' },
  { code: 'si', label: 'සිංහල' },
];

/** The builder's form values for an extraction, using the foods the user chose. */
export function toDraftSeed(result: RecipeExtraction, chosen: Record<number, string | null>): RecipeDraftSeed {
  return {
    name: result.recipeName ?? '',
    servings: result.servings != null ? String(result.servings) : '',
    cooked: result.finalCookedWeightGrams != null ? String(result.finalCookedWeightGrams) : '',
    ingredients: result.ingredients.map((i) => {
      const foodId = chosen[i.position] ?? null;
      return {
        foodId,
        foodName: i.candidates.find((c) => c.foodId === foodId)?.name ?? null,
        name: i.name,
        // A missing or unverified amount is left blank so the user has to enter it.
        quantity: i.quantity != null && i.quantityFoundInText ? String(i.quantity) : '',
        unit: i.unit ?? 'g',
        state: i.state,
        measuredQuantity: '',
        measuredUnit: 'g',
      };
    }),
  };
}

export function RecipeFromTextScreen() {
  const navigation = useNavigation<NativeStackNavigationProp<LogStackParamList>>();
  const { mealType, date } = useRoute<RouteProp<LogStackParamList, 'RecipeFromText'>>().params ?? {};
  const [text, setText] = useState('');
  const [language, setLanguage] = useState('auto');
  const [answers, setAnswers] = useState('');
  const [result, setResult] = useState<RecipeExtraction | null>(null);
  const [chosen, setChosen] = useState<Record<number, string | null>>({});
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  async function analyze(withAnswers: boolean) {
    setBusy(true);
    setError(null);
    try {
      const r = await extractRecipe(text.trim(), language === 'auto' ? undefined : language, withAnswers ? answers.trim() : undefined);
      setResult(r);
      setChosen(Object.fromEntries(r.ingredients.map((i) => [i.position, i.suggestedFoodId])));
    } catch (e) {
      setError(describeApiError(e));
    } finally {
      setBusy(false);
    }
  }

  const questions = result ? [...result.questions, ...result.ingredients.flatMap((i) => i.questions)] : [];

  return (
    <SafeAreaView style={styles.screen} edges={['top']}>
      <ScrollView contentContainerStyle={styles.content} keyboardShouldPersistTaps="handled">
        <View style={styles.header}>
          <Pressable onPress={() => navigation.goBack()} hitSlop={8} accessibilityLabel="Back">
            <MaterialCommunityIcons name="arrow-left" size={24} color={colors.onSurface} />
          </Pressable>
          <Text style={styles.title}>Describe a recipe</Text>
        </View>
        <Text style={styles.hint}>
          Write what went in and how much, in English, Tamil or Sinhala. AI only lists the ingredients; NutriPath
          calculates the nutrition from its food database after you check them.
        </Text>

        <TextInput
          value={text}
          onChangeText={setText}
          multiline
          maxLength={4000}
          style={[styles.input, styles.multiline]}
          placeholder="e.g. Chicken curry for 4: 500 g chicken, 200 ml coconut milk, 2 onions, 1 tbsp oil"
          placeholderTextColor={colors.outline}
          accessibilityLabel="Recipe description"
        />
        <View style={styles.row}>
          {LANGUAGES.map((l) => (
            <Pressable key={l.code} onPress={() => setLanguage(l.code)} style={[styles.pill, language === l.code && styles.pillOn]} accessibilityLabel={`Language ${l.label}`}>
              <Text style={[styles.pillText, language === l.code && styles.pillTextOn]}>{l.label}</Text>
            </Pressable>
          ))}
        </View>
        <Button label={busy ? 'Reading…' : 'Read ingredients'} onPress={() => analyze(false)} disabled={busy || text.trim().length === 0} style={{ marginTop: spacing.sm }} />
        {busy && <ActivityIndicator color={colors.primary} style={{ marginTop: spacing.sm }} />}
        {error && <Text style={styles.error}>{error}</Text>}

        {result?.status === 'not_a_recipe' && (
          <Card style={styles.block}>
            <Text style={styles.body}>That doesn&apos;t look like a recipe. List the ingredients and amounts, or build it by hand.</Text>
          </Card>
        )}

        {result && result.status !== 'not_a_recipe' && (
          <>
            <Card style={styles.block}>
              <Text style={styles.label}>{result.recipeName ?? 'Untitled recipe'}</Text>
              <Text style={styles.hint}>
                {result.servings != null ? `${result.servings} servings` : 'Servings not given'}
                {result.finalCookedWeightGrams != null ? ` · ${result.finalCookedWeightGrams} g cooked` : ''}
              </Text>
              {result.notes.map((n) => (
                <Text key={n} style={styles.hint}>
                  • {n}
                </Text>
              ))}
            </Card>

            {result.ingredients.map((i) => (
              <Card key={i.position} style={styles.block}>
                <Text style={styles.label}>{i.name}</Text>
                <Text style={styles.hint}>&quot;{i.originalText}&quot;</Text>
                <Text style={styles.body}>
                  {i.quantity != null ? `${i.quantity} ${i.unit ?? '(unit?)'}` : 'Amount missing'}
                  {i.state !== 'unknown' ? ` · weighed ${i.state}` : ''}
                </Text>
                {i.quantity != null && !i.quantityFoundInText && (
                  <Text style={styles.warning}>Check this amount: it isn&apos;t written as a number in your text, so you&apos;ll enter it yourself.</Text>
                )}
                {i.candidates.length === 0 ? (
                  <Text style={styles.warning}>No match in the food database yet: choose one in the next step.</Text>
                ) : (
                  <View style={[styles.row, { marginTop: 6 }]}>
                    {i.candidates.map((c) => (
                      <Pressable
                        key={c.foodId}
                        onPress={() => setChosen((m) => ({ ...m, [i.position]: c.foodId }))}
                        style={[styles.pill, chosen[i.position] === c.foodId && styles.pillOn]}
                        accessibilityLabel={`Use ${c.name} for ${i.name}`}
                      >
                        <Text style={[styles.pillText, chosen[i.position] === c.foodId && styles.pillTextOn]}>{c.name}</Text>
                      </Pressable>
                    ))}
                    <Pressable
                      onPress={() => setChosen((m) => ({ ...m, [i.position]: null }))}
                      style={[styles.pill, chosen[i.position] == null && styles.pillOn]}
                      accessibilityLabel={`None of these for ${i.name}`}
                    >
                      <Text style={[styles.pillText, chosen[i.position] == null && styles.pillTextOn]}>None of these</Text>
                    </Pressable>
                  </View>
                )}
              </Card>
            ))}

            {questions.length > 0 && (
              <Card style={styles.block}>
                <Text style={styles.label}>A few questions</Text>
                {questions.map((q) => (
                  <Text key={q} style={styles.body}>
                    • {q}
                  </Text>
                ))}
                <TextInput
                  value={answers}
                  onChangeText={setAnswers}
                  multiline
                  maxLength={2000}
                  style={[styles.input, styles.multiline, { marginTop: spacing.xs }]}
                  placeholder="Your answers, e.g. salt 1 tsp, makes 4 servings"
                  placeholderTextColor={colors.outline}
                  accessibilityLabel="Answers to the questions"
                />
                <Button label="Update with my answers" variant="secondary" onPress={() => analyze(true)} disabled={busy || !answers.trim()} style={{ marginTop: spacing.xs }} />
                <Text style={styles.hint}>Or skip and fill the gaps in the next step.</Text>
              </Card>
            )}

            <Button
              label="Review and save"
              onPress={() => navigation.replace('RecipeEditor', { mealType, date, draft: toDraftSeed(result, chosen) })}
              style={{ marginTop: spacing.md }}
            />
          </>
        )}
      </ScrollView>
    </SafeAreaView>
  );
}

const styles = StyleSheet.create({
  screen: { flex: 1, backgroundColor: colors.surface },
  content: { padding: spacing.margin, paddingBottom: spacing.xl },
  header: { flexDirection: 'row', alignItems: 'center', gap: spacing.sm, marginBottom: spacing.xs },
  title: { ...typography.headlineMd, color: colors.onSurface },
  hint: { ...typography.bodySm, color: colors.onSurfaceVariant, marginTop: 4 },
  body: { ...typography.bodyMd, color: colors.onSurface, marginTop: 4 },
  label: { ...typography.labelLg, color: colors.onSurface },
  warning: { ...typography.bodySm, color: colors.amberCaution, marginTop: 4 },
  error: { ...typography.bodySm, color: colors.error, marginTop: spacing.xs },
  block: { marginTop: spacing.sm },
  row: { flexDirection: 'row', flexWrap: 'wrap', gap: 6, marginTop: spacing.xs },
  input: {
    ...typography.bodyMd,
    paddingHorizontal: spacing.sm,
    borderRadius: radii.md,
    backgroundColor: colors.surfaceContainerLow,
    color: colors.onSurface,
    marginTop: spacing.sm,
  },
  multiline: { minHeight: 110, paddingTop: spacing.xs, textAlignVertical: 'top' },
  pill: { paddingHorizontal: 10, paddingVertical: 6, borderRadius: radii.pill, backgroundColor: colors.surfaceContainer },
  pillOn: { backgroundColor: colors.primary },
  pillText: { ...typography.labelSm, color: colors.onSurface },
  pillTextOn: { color: colors.onPrimary },
});
