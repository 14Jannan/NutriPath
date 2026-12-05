import React, { useCallback, useState } from 'react';
import { View, Text, StyleSheet, ScrollView, Pressable, ActivityIndicator } from 'react-native';
import { SafeAreaView } from 'react-native-safe-area-context';
import { useFocusEffect, useNavigation, useRoute, RouteProp } from '@react-navigation/native';
import { NativeStackNavigationProp } from '@react-navigation/native-stack';
import { MaterialCommunityIcons } from '@expo/vector-icons';
import { Card } from '@/components/Card';
import { LogStackParamList } from '@/navigation/LogStackNavigator';
import { getRecentItems, logRecipe, RecentItem } from '@/api/recipesApi';
import { logMealItemInUnit } from '@/api/mealsApi';
import { describeApiError } from '@/api/client';
import { showAlert } from '@/utils/alert';
import { colors, typography, spacing, radii } from '@/theme';

type Nav = NativeStackNavigationProp<LogStackParamList>;
type Icon = keyof typeof MaterialCommunityIcons.glyphMap;

interface Method {
  key: string;
  icon: Icon;
  title: string;
  detail: string;
  go: (nav: Nav, mealType: string, date: string) => void;
}

// Every way to record what was eaten. Recently logged items are listed below these.
export const ENTRY_METHODS: Method[] = [
  {
    key: 'search',
    icon: 'magnify',
    title: 'Search foods',
    detail: 'The food database, including Sri Lankan dishes',
    go: (nav, mealType, date) => nav.navigate('FoodSearch', { mealType, date }),
  },
  {
    key: 'barcode',
    icon: 'barcode-scan',
    title: 'Scan a barcode',
    detail: 'Packaged products, with an allergy check',
    go: (nav, mealType, date) => nav.navigate('BarcodeScan', { mealType, date }),
  },
  {
    key: 'label',
    icon: 'text-recognition',
    title: 'Read a nutrition label',
    detail: 'Photo or pasted text; you check the values before saving',
    go: (nav, mealType, date) => nav.navigate('LabelScan', { mealType, date }),
  },
  {
    key: 'custom',
    icon: 'pencil-plus-outline',
    title: 'Add your own food',
    detail: 'Type the values from a label',
    go: (nav, mealType, date) => nav.navigate('AddFood', { mealType, date }),
  },
  {
    key: 'recipe',
    icon: 'pot-steam-outline',
    title: 'Build a recipe',
    detail: 'Ingredients in, nutrition per serving out',
    go: (nav, mealType, date) => nav.navigate('RecipeEditor', { mealType, date }),
  },
  {
    key: 'describe',
    icon: 'text-box-search-outline',
    title: 'Describe a recipe',
    detail: 'Write it in your own words; AI lists the ingredients for you to check',
    go: (nav, mealType, date) => nav.navigate('RecipeFromText', { mealType, date }),
  },
  {
    key: 'saved',
    icon: 'book-open-variant',
    title: 'Saved recipes',
    detail: 'Log a serving or a weighed portion',
    go: (nav, mealType, date) => nav.navigate('RecipeList', { mealType, date }),
  },
];

export function AddEntryScreen() {
  const navigation = useNavigation<Nav>();
  const { mealType, date } = useRoute<RouteProp<LogStackParamList, 'AddEntry'>>().params;
  const [recent, setRecent] = useState<RecentItem[] | null>(null);
  const [logging, setLogging] = useState<string | null>(null);

  useFocusEffect(
    useCallback(() => {
      getRecentItems(8)
        .then(setRecent)
        .catch(() => setRecent([]));
    }, [])
  );

  async function relog(item: RecentItem) {
    const key = item.recipeId ?? item.foodId ?? item.name;
    setLogging(key);
    try {
      if (item.kind === 'Recipe' && item.recipeId) {
        // Same portion as last time: servings if it was logged by servings, otherwise grams.
        await logRecipe(
          item.recipeId,
          mealType,
          item.lastServings != null ? { servings: item.lastServings } : { cookedGrams: item.lastQuantity },
          date
        );
      } else if (item.foodId) {
        await logMealItemInUnit(item.foodId, item.lastQuantity, item.lastUnit, mealType, date);
      }
      showAlert('Logged', `${item.name} added to ${mealType}`, 'success');
      navigation.navigate('LogHome');
    } catch (error) {
      showAlert('Could not log it', describeApiError(error));
    } finally {
      setLogging(null);
    }
  }

  return (
    <SafeAreaView style={styles.screen} edges={['top']}>
      <ScrollView contentContainerStyle={styles.content}>
        <View style={styles.header}>
          <Pressable onPress={() => navigation.goBack()} hitSlop={8} accessibilityLabel="Back">
            <MaterialCommunityIcons name="arrow-left" size={24} color={colors.onSurface} />
          </Pressable>
          <Text style={styles.title}>Add to {mealType}</Text>
        </View>

        {ENTRY_METHODS.map((method) => (
          <Pressable
            key={method.key}
            onPress={() => method.go(navigation, mealType, date)}
            accessibilityRole="button"
            accessibilityLabel={method.title}
            style={({ pressed }) => [styles.method, pressed && { opacity: 0.7 }]}
          >
            <View style={styles.methodIcon}>
              <MaterialCommunityIcons name={method.icon} size={22} color={colors.primary} />
            </View>
            <View style={{ flex: 1 }}>
              <Text style={styles.methodTitle}>{method.title}</Text>
              <Text style={styles.methodDetail}>{method.detail}</Text>
            </View>
            <MaterialCommunityIcons name="chevron-right" size={20} color={colors.outline} />
          </Pressable>
        ))}

        <Text style={styles.section}>Recently logged</Text>
        <Card>
          {recent === null && <ActivityIndicator color={colors.primary} />}
          {recent?.length === 0 && <Text style={styles.methodDetail}>Nothing logged in the last 30 days.</Text>}
          {recent?.map((item) => {
            const key = item.recipeId ?? item.foodId ?? item.name;
            const amount = item.lastServings != null ? `${item.lastServings} serving` : `${item.lastQuantity} ${item.lastUnit}`;
            return (
              <View key={key} style={styles.recentRow}>
                <MaterialCommunityIcons
                  name={item.kind === 'Recipe' ? 'pot-steam-outline' : 'food-apple-outline'}
                  size={18}
                  color={colors.onSurfaceVariant}
                />
                <View style={{ flex: 1 }}>
                  <Text style={styles.recentName}>{item.name}</Text>
                  <Text style={styles.methodDetail}>
                    {amount} · logged {item.timesLogged}×
                  </Text>
                </View>
                {logging === key ? (
                  <ActivityIndicator color={colors.primary} />
                ) : (
                  <Pressable
                    onPress={() => relog(item)}
                    disabled={logging !== null}
                    style={styles.relog}
                    accessibilityLabel={`Log ${item.name} again`}
                  >
                    <Text style={styles.relogText}>Log again</Text>
                  </Pressable>
                )}
              </View>
            );
          })}
        </Card>
      </ScrollView>
    </SafeAreaView>
  );
}

const styles = StyleSheet.create({
  screen: { flex: 1, backgroundColor: colors.surface },
  content: { padding: spacing.margin, paddingBottom: spacing.xl },
  header: { flexDirection: 'row', alignItems: 'center', gap: spacing.sm, marginBottom: spacing.md },
  title: { ...typography.headlineMd, color: colors.onSurface },
  method: {
    flexDirection: 'row',
    alignItems: 'center',
    gap: spacing.sm,
    padding: spacing.sm,
    marginBottom: spacing.xs,
    borderRadius: radii.md,
    backgroundColor: colors.surfaceContainerLowest,
  },
  methodIcon: {
    width: 40,
    height: 40,
    borderRadius: radii.pill,
    alignItems: 'center',
    justifyContent: 'center',
    backgroundColor: colors.secondaryFixed,
  },
  methodTitle: { ...typography.labelLg, color: colors.onSurface },
  methodDetail: { ...typography.bodySm, color: colors.onSurfaceVariant },
  section: { ...typography.labelLg, color: colors.onSurface, marginTop: spacing.md, marginBottom: spacing.xs },
  recentRow: { flexDirection: 'row', alignItems: 'center', gap: spacing.sm, paddingVertical: 6 },
  recentName: { ...typography.bodyMd, color: colors.onSurface },
  relog: { paddingHorizontal: 10, paddingVertical: 6, borderRadius: radii.pill, backgroundColor: colors.surfaceContainer },
  relogText: { ...typography.labelMd, color: colors.primary },
});
