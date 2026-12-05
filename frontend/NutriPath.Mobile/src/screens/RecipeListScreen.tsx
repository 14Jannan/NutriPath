import React, { useCallback, useEffect, useState } from 'react';
import { View, Text, StyleSheet, FlatList, Pressable, TextInput, ActivityIndicator } from 'react-native';
import { SafeAreaView } from 'react-native-safe-area-context';
import { useFocusEffect, useNavigation, useRoute, RouteProp } from '@react-navigation/native';
import { NativeStackNavigationProp } from '@react-navigation/native-stack';
import { MaterialCommunityIcons } from '@expo/vector-icons';
import { LogStackParamList } from '@/navigation/LogStackNavigator';
import { listRecipes, RecipeSummary } from '@/api/recipesApi';
import { describeApiError } from '@/api/client';
import { colors, typography, spacing, radii } from '@/theme';

export const COMPLETENESS_LABEL: Record<RecipeSummary['completeness'], { text: string; color: string }> = {
  complete: { text: 'Complete', color: colors.primary },
  partial: { text: 'Some nutrients not listed', color: colors.amberCaution },
  incomplete: { text: 'Needs ingredient details', color: colors.error },
};

export function RecipeListScreen() {
  const navigation = useNavigation<NativeStackNavigationProp<LogStackParamList>>();
  const { mealType, date } = useRoute<RouteProp<LogStackParamList, 'RecipeList'>>().params ?? {};
  const [query, setQuery] = useState('');
  const [recipes, setRecipes] = useState<RecipeSummary[] | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [reload, setReload] = useState(0);

  // Refresh after returning from the editor or a delete.
  useFocusEffect(useCallback(() => setReload((n) => n + 1), []));

  useEffect(() => {
    let cancelled = false;
    const timer = setTimeout(() => {
      listRecipes(query.trim() || undefined)
        .then((list) => {
          if (!cancelled) {
            setRecipes(list);
            setError(null);
          }
        })
        .catch((e) => !cancelled && setError(describeApiError(e)));
    }, 300);
    return () => {
      cancelled = true;
      clearTimeout(timer);
    };
  }, [query, reload]);

  return (
    <SafeAreaView style={styles.screen} edges={['top']}>
      <View style={styles.header}>
        <Pressable onPress={() => navigation.goBack()} hitSlop={8} accessibilityLabel="Back">
          <MaterialCommunityIcons name="arrow-left" size={24} color={colors.onSurface} />
        </Pressable>
        <Text style={styles.title}>My recipes</Text>
        <Pressable
          onPress={() => navigation.navigate('RecipeEditor', { mealType, date })}
          style={styles.newButton}
          accessibilityLabel="New recipe"
        >
          <MaterialCommunityIcons name="plus" size={18} color={colors.onPrimary} />
          <Text style={styles.newText}>New</Text>
        </Pressable>
      </View>
      <TextInput
        value={query}
        onChangeText={setQuery}
        placeholder="Search your recipes"
        placeholderTextColor={colors.outline}
        style={styles.search}
        accessibilityLabel="Search your recipes"
      />
      {error && <Text style={styles.error}>{error}</Text>}
      {recipes === null && !error ? (
        <ActivityIndicator color={colors.primary} style={{ marginTop: spacing.lg }} />
      ) : (
        <FlatList
          data={recipes ?? []}
          keyExtractor={(r) => r.id}
          contentContainerStyle={{ padding: spacing.margin, paddingTop: 0 }}
          ListEmptyComponent={
            <Text style={styles.empty}>
              {query ? 'No recipes match.' : 'No saved recipes yet. Build one from its ingredients.'}
            </Text>
          }
          renderItem={({ item }) => {
            const status = COMPLETENESS_LABEL[item.completeness];
            return (
              <Pressable
                style={({ pressed }) => [styles.row, pressed && { opacity: 0.7 }]}
                onPress={() => navigation.navigate('RecipeDetail', { recipeId: item.id, mealType, date })}
                accessibilityRole="button"
              >
                <View style={{ flex: 1 }}>
                  <Text style={styles.name}>{item.name}</Text>
                  <Text style={styles.detail}>
                    {item.caloriesPerServing != null ? `${Math.round(item.caloriesPerServing)} kcal per serving` : 'Calories not available'}
                    {' · '}
                    {item.servings} servings
                  </Text>
                  <Text style={[styles.detail, { color: status.color }]}>{status.text}</Text>
                </View>
                <MaterialCommunityIcons name="chevron-right" size={20} color={colors.outline} />
              </Pressable>
            );
          }}
        />
      )}
    </SafeAreaView>
  );
}

const styles = StyleSheet.create({
  screen: { flex: 1, backgroundColor: colors.surface },
  header: { flexDirection: 'row', alignItems: 'center', gap: spacing.sm, padding: spacing.margin },
  title: { ...typography.headlineMd, color: colors.onSurface, flex: 1 },
  newButton: {
    flexDirection: 'row',
    alignItems: 'center',
    gap: 4,
    paddingHorizontal: 12,
    paddingVertical: 6,
    borderRadius: radii.pill,
    backgroundColor: colors.primary,
  },
  newText: { ...typography.labelMd, color: colors.onPrimary },
  search: {
    ...typography.bodyMd,
    marginHorizontal: spacing.margin,
    marginBottom: spacing.sm,
    paddingHorizontal: spacing.sm,
    height: 44,
    borderRadius: radii.md,
    backgroundColor: colors.surfaceContainerLow,
    color: colors.onSurface,
  },
  row: {
    flexDirection: 'row',
    alignItems: 'center',
    padding: spacing.sm,
    marginBottom: spacing.xs,
    borderRadius: radii.md,
    backgroundColor: colors.surfaceContainerLowest,
  },
  name: { ...typography.labelLg, color: colors.onSurface },
  detail: { ...typography.bodySm, color: colors.onSurfaceVariant },
  empty: { ...typography.bodyMd, color: colors.onSurfaceVariant, textAlign: 'center', marginTop: spacing.lg },
  error: { ...typography.bodySm, color: colors.error, marginHorizontal: spacing.margin },
});
