import React from 'react';
import { View, Text, StyleSheet } from 'react-native';
import type { NutrientValue } from '@/api/recipesApi';
import { colors, typography, spacing } from '@/theme';

interface NutrientTableProps {
  values: NutrientValue[];
  // Only these keys, in this order; defaults to the main label nutrients.
  keys?: string[];
}

const MAIN = ['calories', 'protein', 'carbs', 'fat', 'saturatedFat', 'fiber', 'sugar', 'sodium'];

function format(v: NutrientValue): string {
  const digits = v.unit === 'kcal' || v.unit === 'mg' ? 0 : 1;
  const show = (n: number) => `${n.toFixed(digits)} ${v.unit}`;
  if (v.value != null) return show(v.value);
  // Unknown for some ingredient: show what is known as a minimum, never as the total.
  return v.knownValue > 0 ? `at least ${show(v.knownValue)}` : 'Not listed';
}

/** Backend-calculated nutrients. Incomplete values are labelled, not shown as zero. */
export function NutrientTable({ values, keys = MAIN }: NutrientTableProps) {
  const rows = keys.map((k) => values.find((v) => v.key === k)).filter((v): v is NutrientValue => !!v);
  return (
    <View>
      {rows.map((v) => (
        <View key={v.key} style={styles.row} accessibilityLabel={`${v.label}: ${format(v)}`}>
          <Text style={styles.label}>{v.label}</Text>
          <Text style={[styles.value, !v.complete && styles.incomplete]}>{format(v)}</Text>
        </View>
      ))}
      {rows.some((v) => !v.complete) && (
        <Text style={styles.note}>
          {'"At least" and "Not listed" mean an ingredient\'s source doesn\'t report that nutrient: unknown, not zero.'}
        </Text>
      )}
    </View>
  );
}

const styles = StyleSheet.create({
  row: { flexDirection: 'row', justifyContent: 'space-between', paddingVertical: 4 },
  label: { ...typography.bodyMd, color: colors.onSurface },
  value: { ...typography.labelMd, color: colors.onSurface },
  incomplete: { color: colors.amberCaution },
  note: { ...typography.labelSm, color: colors.onSurfaceVariant, marginTop: spacing.xs },
});
