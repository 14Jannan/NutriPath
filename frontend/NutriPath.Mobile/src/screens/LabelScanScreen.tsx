import React, { useEffect, useRef, useState } from 'react';
import { ActivityIndicator, Linking, Pressable, ScrollView, StyleSheet, Text, TextInput, View } from 'react-native';
import { SafeAreaView } from 'react-native-safe-area-context';
import { useIsFocused, useNavigation, useRoute, type RouteProp } from '@react-navigation/native';
import type { NativeStackNavigationProp } from '@react-navigation/native-stack';
import { MaterialCommunityIcons } from '@expo/vector-icons';
import { CameraView, useCameraPermissions } from 'expo-camera';
import { Button } from '@/components/Button';
import { Card } from '@/components/Card';
import { getLabelScanStatus, parseLabelText, scanLabelPhoto, type LabelReading } from '@/api/foodsApi';
import { describeApiError } from '@/api/client';
import type { LabelPrefill, LogStackParamList } from '@/navigation/LogStackNavigator';
import { formatNutrient } from '@/utils/nutrients';
import { colors, radii, spacing, typography } from '@/theme';

/** The AddFood form values for a reading. */
export function toPrefill(r: LabelReading): LabelPrefill {
  return {
    calories: r.calories,
    proteinGrams: r.proteinGrams,
    carbsGrams: r.carbsGrams,
    fatGrams: r.fatGrams,
    fiberGrams: r.fiberGrams,
    sugarGrams: r.sugarGrams,
    sodiumMilligrams: r.sodiumMilligrams,
    saturatedFatGrams: r.saturatedFatGrams,
    transFatGrams: r.transFatGrams,
    addedSugarGrams: r.addedSugarGrams,
    basis: r.basis,
    servingAmount: r.servingAmount,
    servingLabel: r.servingLabel,
  };
}

/**
 * Reads a nutrition label into the "add your own food" form. With an OCR provider configured the
 * user can photograph the table; pasting the text (e.g. copied with the phone's own text
 * recognition) always works. Every value is checked by the user on the next screen.
 */
export function LabelScanScreen() {
  const navigation = useNavigation<NativeStackNavigationProp<LogStackParamList>>();
  const { mealType, date } = useRoute<RouteProp<LogStackParamList, 'LabelScan'>>().params;
  const focused = useIsFocused();
  const [permission, requestPermission] = useCameraPermissions();
  const camera = useRef<CameraView>(null);
  const [photoAvailable, setPhotoAvailable] = useState<boolean | null>(null);
  const [text, setText] = useState('');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [reading, setReading] = useState<LabelReading | null>(null);

  useEffect(() => {
    getLabelScanStatus()
      .then((s) => setPhotoAvailable(s.imageScanAvailable))
      .catch(() => setPhotoAvailable(false));
  }, []);

  async function run(read: () => Promise<{ reading: LabelReading }>) {
    setBusy(true);
    setError(null);
    try {
      setReading((await read()).reading);
    } catch (e) {
      setError(describeApiError(e));
    } finally {
      setBusy(false);
    }
  }

  async function takePhoto() {
    const picture = await camera.current?.takePictureAsync({ quality: 0.7, shutterSound: false });
    if (picture?.uri) await run(() => scanLabelPhoto(picture.uri));
  }

  const rows: [string, number | null, string][] = reading
    ? [
        ['Calories', reading.calories, 'kcal'],
        ['Protein', reading.proteinGrams, 'g'],
        ['Carbs', reading.carbsGrams, 'g'],
        ['Fat', reading.fatGrams, 'g'],
        ['Saturated fat', reading.saturatedFatGrams, 'g'],
        ['Fibre', reading.fiberGrams, 'g'],
        ['Sugar', reading.sugarGrams, 'g'],
        ['Sodium', reading.sodiumMilligrams, 'mg'],
      ]
    : [];

  return (
    <SafeAreaView style={styles.screen} edges={['top']}>
      <View style={styles.header}>
        <Pressable onPress={() => navigation.goBack()} hitSlop={8} accessibilityRole="button" accessibilityLabel="Back">
          <MaterialCommunityIcons name="arrow-left" size={22} color={colors.onSurface} />
        </Pressable>
        <Text style={styles.title}>Read a nutrition label</Text>
      </View>
      <ScrollView contentContainerStyle={styles.content} keyboardShouldPersistTaps="handled">
        {!reading && photoAvailable && (
          <View style={styles.cameraBox}>
            {!permission ? (
              <ActivityIndicator color={colors.primary} />
            ) : !permission.granted ? (
              <View style={styles.center}>
                <Text style={styles.body}>Allow the camera to photograph the nutrition table. The photo is read, then discarded.</Text>
                {permission.canAskAgain ? (
                  <Button label="Allow camera" onPress={() => void requestPermission()} />
                ) : (
                  <Button label="Open settings" variant="secondary" onPress={() => void Linking.openSettings()} />
                )}
              </View>
            ) : focused ? (
              <CameraView ref={camera} style={StyleSheet.absoluteFill} facing="back" />
            ) : null}
          </View>
        )}
        {!reading && photoAvailable && permission?.granted && (
          <Button label={busy ? 'Reading…' : 'Take photo'} onPress={() => void takePhoto()} disabled={busy} style={{ marginTop: spacing.sm }} />
        )}

        {!reading && (
          <Card style={styles.block}>
            <Text style={styles.label}>{photoAvailable ? 'Or paste the label text' : 'Paste the label text'}</Text>
            <Text style={styles.hint}>
              Copy the nutrition table with your phone&apos;s camera text tool, then paste it here.
            </Text>
            <TextInput
              value={text}
              onChangeText={setText}
              multiline
              maxLength={6000}
              style={styles.input}
              placeholder={'Per 100g\nEnergy 378 kcal\nProtein 8.2 g\n…'}
              placeholderTextColor={colors.outline}
              accessibilityLabel="Label text"
            />
            <Button label="Read values" variant="secondary" onPress={() => void run(() => parseLabelText(text))} disabled={busy || !text.trim()} />
          </Card>
        )}

        {busy && <ActivityIndicator color={colors.primary} style={{ marginTop: spacing.sm }} />}
        {error && <Text style={styles.error}>{error}</Text>}

        {reading && (
          <Card style={styles.block}>
            <Text style={styles.label}>
              {reading.basis ? `Per 100 ${reading.basis === 'ml' ? 'mL' : 'g'}` : 'Amount these values are for: unknown'}
            </Text>
            {rows.map(([label, value, unit]) => (
              <View key={label} style={styles.row}>
                <Text style={styles.body}>{label}</Text>
                <Text style={[styles.value, value === null && styles.unknown]}>{formatNutrient(value, unit, unit === 'g' ? 1 : 0)}</Text>
              </View>
            ))}
            {[...reading.derived, ...reading.warnings].map((w) => (
              <Text key={w} style={styles.warning}>
                {w}
              </Text>
            ))}
            {reading.missing.length > 0 && (
              <Text style={styles.warning}>Not found: {reading.missing.join(', ')}. Type them on the next screen.</Text>
            )}
            <Button
              label="Check and save"
              onPress={() => navigation.replace('AddFood', { mealType, date, prefill: toPrefill(reading) })}
              disabled={!reading.basis}
              style={{ marginTop: spacing.sm }}
            />
            <Button label="Start again" variant="secondary" onPress={() => setReading(null)} style={{ marginTop: spacing.xs }} />
          </Card>
        )}
      </ScrollView>
    </SafeAreaView>
  );
}

const styles = StyleSheet.create({
  screen: { flex: 1, backgroundColor: colors.surface },
  header: { flexDirection: 'row', alignItems: 'center', gap: spacing.sm, paddingHorizontal: spacing.margin, height: 56 },
  title: { ...typography.headlineMd, fontSize: 16, color: colors.onSurface },
  content: { padding: spacing.margin, paddingTop: 0, paddingBottom: spacing.xl },
  cameraBox: {
    height: 320,
    borderRadius: radii.lg,
    overflow: 'hidden',
    backgroundColor: colors.surfaceContainer,
    justifyContent: 'center',
  },
  center: { padding: spacing.md, gap: spacing.sm, alignItems: 'center' },
  block: { marginTop: spacing.sm, gap: spacing.xs },
  label: { ...typography.labelLg, color: colors.onSurface },
  hint: { ...typography.bodySm, color: colors.onSurfaceVariant },
  body: { ...typography.bodyMd, color: colors.onSurface },
  value: { ...typography.labelMd, color: colors.onSurface },
  unknown: { color: colors.onSurfaceVariant },
  row: { flexDirection: 'row', justifyContent: 'space-between', paddingVertical: 3 },
  input: {
    ...typography.bodyMd,
    minHeight: 120,
    padding: spacing.sm,
    textAlignVertical: 'top',
    borderRadius: radii.md,
    backgroundColor: colors.surfaceContainerLow,
    color: colors.onSurface,
  },
  warning: { ...typography.bodySm, color: colors.amberCaution },
  error: { ...typography.bodySm, color: colors.error, marginTop: spacing.xs },
});
