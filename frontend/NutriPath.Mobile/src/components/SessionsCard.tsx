import React, { useCallback, useEffect, useState } from 'react';
import { Pressable, StyleSheet, Text, View } from 'react-native';
import { MaterialCommunityIcons } from '@expo/vector-icons';
import { Card } from '@/components/Card';
import { Button } from '@/components/Button';
import { describeApiError } from '@/api/client';
import { listSessions, revokeOtherSessions, revokeSession, type DeviceSession } from '@/api/accountApi';
import { confirmAction, showAlert } from '@/utils/alert';
import { colors, spacing, typography } from '@/theme';

const when = (iso: string) => new Date(iso).toLocaleDateString(undefined, { day: 'numeric', month: 'short', year: 'numeric' });

/** Devices signed in to this account, with sign-out per device or for every other device. */
export function SessionsCard() {
  const [sessions, setSessions] = useState<DeviceSession[]>([]);

  const load = useCallback(() => {
    listSessions().then(setSessions).catch(() => setSessions([]));
  }, []);
  useEffect(load, [load]);

  function signOut(session: DeviceSession) {
    confirmAction('Sign out this device?', session.deviceName, 'Sign out', async () => {
      try {
        await revokeSession(session.id);
        showAlert('Signed out', session.deviceName, 'success');
        load();
      } catch (e) {
        showAlert('Could not sign it out', describeApiError(e));
      }
    }, true);
  }

  function signOutOthers() {
    confirmAction('Sign out every other device?', 'This device stays signed in.', 'Sign out others', async () => {
      try {
        await revokeOtherSessions();
        showAlert('Other devices signed out', undefined, 'success');
        load();
      } catch (e) {
        showAlert('Could not sign them out', describeApiError(e));
      }
    }, true);
  }

  if (sessions.length === 0) return null;
  const others = sessions.filter((s) => !s.isCurrent);

  return (
    <Card style={{ marginTop: spacing.sm }}>
      <Text style={styles.title}>Signed-in devices</Text>
      {sessions.map((s) => (
        <View key={s.id} style={styles.row}>
          <MaterialCommunityIcons name={s.client === 'web' ? 'monitor' : 'cellphone'} size={20} color={colors.onSurfaceVariant} />
          <View style={{ flex: 1 }}>
            <Text style={styles.name}>
              {s.deviceName}
              {s.isCurrent ? ' (this device)' : ''}
            </Text>
            <Text style={styles.meta}>
              Signed in {when(s.createdAtUtc)} · last used {when(s.lastUsedAtUtc)}
            </Text>
          </View>
          {!s.isCurrent && (
            <Pressable onPress={() => signOut(s)} hitSlop={8} accessibilityLabel={`Sign out ${s.deviceName}`}>
              <Text style={styles.action}>Sign out</Text>
            </Pressable>
          )}
        </View>
      ))}
      {others.length > 0 && (
        <Button label="Sign out all other devices" variant="secondary" onPress={signOutOthers} style={{ marginTop: spacing.sm }} />
      )}
    </Card>
  );
}

const styles = StyleSheet.create({
  title: { ...typography.labelLg, color: colors.onSurface, marginBottom: spacing.xs },
  row: { flexDirection: 'row', alignItems: 'center', gap: spacing.sm, paddingVertical: 6 },
  name: { ...typography.bodyMd, color: colors.onSurface },
  meta: { ...typography.bodySm, color: colors.onSurfaceVariant },
  action: { ...typography.labelMd, color: colors.error },
});
