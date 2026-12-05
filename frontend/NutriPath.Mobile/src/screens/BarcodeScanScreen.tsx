import React, { useCallback, useRef, useState } from 'react';
import { ActivityIndicator, Image, Linking, Pressable, ScrollView, StyleSheet, Text, TextInput, View } from 'react-native';
import { SafeAreaView } from 'react-native-safe-area-context';
import { useIsFocused, useNavigation, useRoute, type RouteProp } from '@react-navigation/native';
import type { NativeStackNavigationProp } from '@react-navigation/native-stack';
import { MaterialCommunityIcons } from '@expo/vector-icons';
import { CameraView, useCameraPermissions, type BarcodeScanningResult } from 'expo-camera';
import { isAxiosError } from 'axios';
import { importBarcode, type PackagedImport } from '@/api/foodsApi';
import { formatNutrient } from '@/utils/nutrients';
import { describeApiError } from '@/api/client';
import { Button } from '@/components/Button';
import { Card } from '@/components/Card';
import type { LogStackParamList } from '@/navigation/LogStackNavigator';
import { colors, radii, spacing, typography } from '@/theme';

type Nav = NativeStackNavigationProp<LogStackParamList, 'BarcodeScan'>;

// GTIN-8, UPC-A (12), EAN-13 and GTIN-14: digits only. The server checks the check digit.
export const looksLikeBarcode = (value: string) => /^(\d{8}|\d{12,14})$/.test(value.trim());

const levelText = { contains: 'Contains', 'may contain': 'May contain', ingredient: 'Listed in ingredients', unknown: 'Not checkable' } as const;

export function BarcodeScanScreen() {
  const navigation = useNavigation<Nav>();
  const { mealType, date, forRecipe } = useRoute<RouteProp<LogStackParamList, 'BarcodeScan'>>().params;
  const focused = useIsFocused();
  const [permission, requestPermission] = useCameraPermissions();
  const [torch, setTorch] = useState(false);
  const [manual, setManual] = useState('');
  const [busy, setBusy] = useState(false);
  const [product, setProduct] = useState<PackagedImport | null>(null);
  const [problem, setProblem] = useState<{ message: string; notFound: boolean } | null>(null);
  // The camera reports the same code many times a second: handle one at a time.
  const handling = useRef(false);

  const lookUp = useCallback(async (code: string) => {
    const barcode = code.trim();
    if (handling.current) return;
    if (!looksLikeBarcode(barcode)) {
      setProblem({ message: 'That doesn’t look like a product barcode (8, 12, 13 or 14 digits).', notFound: false });
      return;
    }
    handling.current = true;
    setBusy(true);
    setProblem(null);
    try {
      setProduct(await importBarcode(barcode));
    } catch (error) {
      const status = isAxiosError(error) ? error.response?.status : undefined;
      setProblem({ message: describeApiError(error), notFound: status === 404 || status === 422 });
    } finally {
      setBusy(false);
      handling.current = false;
    }
  }, []);

  const onScanned = useCallback((result: BarcodeScanningResult) => {
    if (!product && !problem) void lookUp(result.data);
  }, [lookUp, problem, product]);

  const reset = () => {
    setProduct(null);
    setProblem(null);
    setManual('');
  };

  const scanning = !product && !problem && !busy;

  return (
    <SafeAreaView style={styles.screen} edges={['top']}>
      <View style={styles.header}>
        <Pressable onPress={() => navigation.goBack()} style={styles.iconButton} accessibilityRole="button" accessibilityLabel="Back">
          <MaterialCommunityIcons name="arrow-left" size={22} color={colors.onSurface} />
        </Pressable>
        <Text style={styles.headerTitle}>Scan a barcode</Text>
        {permission?.granted && scanning && (
          <Pressable onPress={() => setTorch((t) => !t)} style={styles.iconButton} accessibilityRole="button"
            accessibilityLabel={torch ? 'Turn torch off' : 'Turn torch on'}>
            <MaterialCommunityIcons name={torch ? 'flashlight-off' : 'flashlight'} size={22} color={colors.onSurface} />
          </Pressable>
        )}
      </View>

      <ScrollView contentContainerStyle={styles.content} keyboardShouldPersistTaps="handled">
        {!product && !problem && (
          <View style={styles.cameraBox}>
            {!permission ? (
              <ActivityIndicator color={colors.primary} />
            ) : !permission.granted ? (
              <View style={styles.permission}>
                <MaterialCommunityIcons name="camera-outline" size={36} color={colors.primary} />
                <Text style={styles.permissionText}>
                  NutriPath needs the camera to read barcodes. Photos aren’t taken or saved.
                </Text>
                {permission.canAskAgain ? (
                  <Button label="Allow camera" onPress={() => void requestPermission()} style={styles.permissionButton} />
                ) : (
                  <Button label="Open settings" variant="secondary" onPress={() => void Linking.openSettings()} style={styles.permissionButton} />
                )}
              </View>
            ) : focused ? (
              <CameraView
                style={StyleSheet.absoluteFill}
                facing="back"
                enableTorch={torch}
                barcodeScannerSettings={{ barcodeTypes: ['ean13', 'ean8', 'upc_a', 'upc_e'] }}
                onBarcodeScanned={scanning ? onScanned : undefined}
              />
            ) : null}
            {permission?.granted && <View pointerEvents="none" style={styles.frame} />}
            {busy && (
              <View style={styles.busy}>
                <ActivityIndicator color={colors.onPrimary} />
                <Text style={styles.busyText}>Looking up the product…</Text>
              </View>
            )}
          </View>
        )}

        {!product && !problem && (
          <View style={styles.manualRow}>
            <TextInput
              value={manual}
              onChangeText={(t) => setManual(t.replace(/\D/g, ''))}
              placeholder="Or type the barcode number"
              placeholderTextColor={colors.outline}
              keyboardType="number-pad"
              maxLength={14}
              style={styles.manualInput}
              accessibilityLabel="Barcode number"
              onSubmitEditing={() => void lookUp(manual)}
            />
            <Button label="Look up" onPress={() => void lookUp(manual)} disabled={busy || manual.length < 8} style={styles.lookUp} />
          </View>
        )}

        {problem && (
          <Card style={styles.card}>
            <MaterialCommunityIcons name={problem.notFound ? 'package-variant-closed-remove' : 'alert-circle-outline'} size={28} color={colors.amberCaution} />
            <Text style={styles.problemText} accessibilityLiveRegion="polite">{problem.message}</Text>
            {problem.notFound && (
              <Button label="Add it from the label" onPress={() => navigation.replace('AddFood', { mealType, date })} />
            )}
            <Button label="Scan again" variant="secondary" onPress={reset} />
          </Card>
        )}

        {product && (
          <ProductResult
            product={product}
            actionLabel={forRecipe ? 'Add to recipe' : undefined}
            onLog={() =>
              forRecipe
                ? // Back to the recipe being built, which adds the product as an ingredient.
                  navigation.popTo(
                    'RecipeEditor',
                    { scanned: { foodId: product.food.id, name: product.food.name, basis: product.food.basis === 'ml' ? 'ml' : 'g', nonce: Date.now() } },
                    { merge: true }
                  )
                : navigation.replace('FoodDetail', { foodId: product.food.id, mealType, date })
            }
            onRescan={reset}
          />
        )}
      </ScrollView>
    </SafeAreaView>
  );
}

function ProductResult({ product, onLog, onRescan, actionLabel }: { product: PackagedImport; onLog: () => void; onRescan: () => void; actionLabel?: string }) {
  const f = product.food;
  // "unknown" entries mean there was nothing to check against, shown as the caution below, not a match.
  const warned = product.allergyMatches.some((m) => m.level !== 'unknown');
  return (
    <>
      <Card style={styles.card}>
        <View style={styles.productHeader}>
          {product.imageUrl ? (
            <Image source={{ uri: product.imageUrl }} style={styles.productImage} accessibilityIgnoresInvertColors accessibilityLabel={f.name} />
          ) : (
            <View style={[styles.productImage, styles.noImage]}><MaterialCommunityIcons name="package-variant" size={28} color={colors.outline} /></View>
          )}
          <View style={{ flex: 1 }}>
            <Text style={styles.productName}>{f.name}</Text>
            <Text style={styles.muted}>Barcode {product.barcode}</Text>
          </View>
        </View>

        {warned && (
          <View style={[styles.notice, styles.danger]} accessibilityRole="alert">
            <MaterialCommunityIcons name="alert-octagon" size={20} color={colors.error} />
            <View style={{ flex: 1 }}>
              <Text style={[styles.noticeTitle, { color: colors.error }]}>Allergy warning</Text>
              {product.allergyMatches.filter((m) => m.level !== 'unknown').map((m) => (
                <Text key={m.allergy} style={styles.noticeText}>{levelText[m.level]}: {m.allergy}</Text>
              ))}
            </View>
          </View>
        )}
        {!warned && product.allergenInfoMissing && (
          <View style={[styles.notice, styles.caution]}>
            <MaterialCommunityIcons name="help-circle-outline" size={20} color={colors.amberCaution} />
            <Text style={[styles.noticeText, { flex: 1 }]}>No allergen information is listed for this product. Check the package label before eating it.</Text>
          </View>
        )}
        {!warned && !product.allergenInfoMissing && (
          <Text style={styles.muted}>None of your listed allergies were found in its allergen information. Labels can change, so check the package too.</Text>
        )}

        {(product.allergens || product.mayContain) && (
          <View style={{ gap: 2 }}>
            {product.allergens && <Text style={styles.detail}><Text style={styles.detailLabel}>Contains: </Text>{product.allergens}</Text>}
            {product.mayContain && <Text style={styles.detail}><Text style={styles.detailLabel}>May contain: </Text>{product.mayContain}</Text>}
          </View>
        )}

        <View style={styles.nutrients}>
          {([
            ['Calories', formatNutrient(f.calories, 'kcal', 0)], ['Protein', formatNutrient(f.proteinGrams, 'g')], ['Carbs', formatNutrient(f.carbsGrams, 'g')],
            ['Fat', formatNutrient(f.fatGrams, 'g')], ['Fibre', formatNutrient(f.fiberGrams, 'g')], ['Sugar', formatNutrient(f.sugarGrams, 'g')], ['Sodium', formatNutrient(f.sodiumMilligrams, 'mg', 0)],
          ] as const).map(([label, value]) => (
            <View key={label} style={styles.nutrient}>
              <Text style={styles.muted}>{label}</Text>
              <Text style={styles.nutrientValue}>{value}</Text>
            </View>
          ))}
        </View>
        <Text style={styles.muted}>
          {product.basis === 'ml' ? 'Per 100 mL.' : 'Per 100 g.'}{' '}
          {"\"Not listed\" means the source doesn't report it: unknown, not zero."}
        </Text>
        {product.basisConfirmed === false && (
          <View style={[styles.notice, styles.caution]}>
            <MaterialCommunityIcons name="scale-balance" size={20} color={colors.amberCaution} />
            <Text style={[styles.noticeText, { flex: 1 }]}>{"The source doesn't say whether this is measured by weight or volume. Check the label before relying on these values."}</Text>
          </View>
        )}
        {product.derivedValues?.map((d) => (
          <Text key={d} style={styles.muted}>Calculated: {d}</Text>
        ))}

        <Text
          style={styles.source}
          accessibilityRole="link"
          onPress={() => void Linking.openURL(product.sourceUrl).catch(() => {})}
        >
          Data: {product.sourceName} contributors (ODbL). Community-provided; check the label.
        </Text>
      </Card>
      <Button label={actionLabel ?? 'Log this food'} onPress={onLog} variant={warned ? 'secondary' : 'primary'} />
      <Button label="Scan another" variant="secondary" onPress={onRescan} />
    </>
  );
}

const styles = StyleSheet.create({
  screen: { flex: 1, backgroundColor: colors.surface },
  header: { flexDirection: 'row', alignItems: 'center', gap: spacing.sm, paddingHorizontal: spacing.margin, height: 56 },
  headerTitle: { ...typography.headlineMd, fontSize: 16, color: colors.onSurface, flex: 1 },
  iconButton: { width: 40, height: 40, alignItems: 'center', justifyContent: 'center' },
  content: { padding: spacing.margin, gap: spacing.md, paddingBottom: spacing.xl },
  cameraBox: {
    height: 320, borderRadius: radii.lg, overflow: 'hidden', backgroundColor: colors.onSurface,
    alignItems: 'center', justifyContent: 'center',
  },
  frame: {
    position: 'absolute', left: '12%', right: '12%', top: '32%', bottom: '32%',
    borderWidth: 2, borderColor: colors.onPrimary, borderRadius: radii.md,
  },
  busy: { position: 'absolute', top: 0, left: 0, right: 0, bottom: 0, backgroundColor: 'rgba(0,0,0,0.45)', alignItems: 'center', justifyContent: 'center', gap: spacing.sm },
  busyText: { ...typography.labelLg, color: colors.onPrimary },
  permission: { alignItems: 'center', gap: spacing.sm, padding: spacing.lg, backgroundColor: colors.surface, alignSelf: 'stretch', flex: 1, justifyContent: 'center' },
  permissionText: { ...typography.bodyMd, color: colors.onSurfaceVariant, textAlign: 'center' },
  permissionButton: { alignSelf: 'stretch' },
  manualRow: { flexDirection: 'row', gap: spacing.sm, alignItems: 'center' },
  manualInput: {
    flex: 1, height: 48, borderRadius: radii.md, paddingHorizontal: spacing.md, backgroundColor: colors.surfaceContainerLowest,
    ...typography.bodyMd, color: colors.onSurface,
  },
  lookUp: { paddingHorizontal: spacing.md },
  card: { gap: spacing.sm },
  problemText: { ...typography.bodyMd, color: colors.onSurface },
  productHeader: { flexDirection: 'row', gap: spacing.md, alignItems: 'center' },
  productImage: { width: 64, height: 64, borderRadius: radii.md, backgroundColor: colors.surfaceContainer },
  noImage: { alignItems: 'center', justifyContent: 'center' },
  productName: { ...typography.labelLg, fontSize: 16, color: colors.onSurface },
  muted: { ...typography.bodySm, color: colors.onSurfaceVariant },
  notice: { flexDirection: 'row', gap: spacing.sm, padding: spacing.sm, borderRadius: radii.md },
  danger: { backgroundColor: '#FDECEC' },
  caution: { backgroundColor: colors.amberSoft },
  noticeTitle: { ...typography.labelLg },
  noticeText: { ...typography.bodySm, color: colors.onSurface },
  detail: { ...typography.bodySm, color: colors.onSurface },
  detailLabel: { ...typography.labelMd },
  nutrients: { flexDirection: 'row', flexWrap: 'wrap', gap: spacing.sm },
  nutrient: { minWidth: '28%', padding: spacing.xs, borderRadius: radii.md, backgroundColor: colors.surfaceContainerLow },
  nutrientValue: { ...typography.labelLg, color: colors.onSurface },
  source: { ...typography.bodySm, color: colors.primary, textDecorationLine: 'underline' },
});
