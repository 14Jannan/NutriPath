/** Formats a possibly-unknown nutrient value; unknown is never shown as 0. */
export function formatNutrient(value: number | null | undefined, unit: string, digits = 1): string {
  if (value === null || value === undefined) return 'Not listed';
  const factor = 10 ** digits;
  return `${Math.round(value * factor) / factor} ${unit}`;
}
