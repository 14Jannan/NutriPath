import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { FlaskConical } from 'lucide-react';
import { api } from '@/api/client';
import { Badge, Button, Card, CardHeader, EmptyState, ErrorState, Field, Input, LoadingState, Select } from '@/components/ui';
import { useAction } from '@/lib/hooks';
import { useAuth } from '@/providers/auth';
import { formatDateTime } from '@/lib/utils';

export interface ModelEvaluationCase { id: string; language: string; passed: boolean; validOutput: boolean; corrected: boolean; problems: string[]; tokens: number; latencyMs: number }
export interface ModelEvaluationReport {
  provider: string; model: string; templateKey: string; fingerprint: string; ranAtUtc: string;
  passed: number; total: number; recommended: boolean; cases: ModelEvaluationCase[];
}
interface Listing { passThreshold: number; suite: { id: string; language: string }[]; reports: ModelEvaluationReport[] }

/**
 * Runs the fixed synthetic recipe-extraction suite against a model before it is activated. Only
 * synthetic text is sent; scores are kept, model replies are not.
 */
export function ModelEvaluationCard() {
  const { can } = useAuth();
  const allowed = can('ai.evaluate');
  const listing = useQuery({ queryKey: ['model-evaluations'], queryFn: () => api<Listing>('/api/admin/ai/model-evaluations'), enabled: allowed });
  const [provider, setProvider] = useState('Groq');
  const [model, setModel] = useState('');
  const [open, setOpen] = useState<string | null>(null);
  const run = useAction(
    () => api<ModelEvaluationReport>('/api/admin/ai/model-evaluations', { method: 'POST', body: { provider, model } }),
    { success: (r) => `${r.model}: ${r.passed} of ${r.total} cases passed.`, invalidate: [['model-evaluations']] },
  );
  if (!allowed) return null;

  return (
    <Card>
      <CardHeader
        title="Model evaluation"
        icon={<FlaskConical className="h-4 w-4" />}
        description="Checks a model against fixed synthetic recipes (English, Sinhala, Tamil, ambiguous, off-topic, prompt injection) before you activate it. A model NutriPath doesn't know needs a passing run against the current prompt."
      />
      <div className="grid gap-3 px-5 pb-4 sm:grid-cols-[10rem_1fr_auto] sm:items-end">
        <Field label="Provider" htmlFor="eval-provider">
          <Select id="eval-provider" value={provider} onChange={(e) => setProvider(e.target.value)}>
            <option value="Groq">Groq</option>
            <option value="Gemini">Gemini</option>
          </Select>
        </Field>
        <Field label="Model" htmlFor="eval-model">
          <Input id="eval-model" className="font-mono" value={model} maxLength={100} onChange={(e) => setModel(e.target.value.trim())} />
        </Field>
        <Button loading={run.isPending} disabled={!model} onClick={() => run.mutate(undefined)}>Run evaluation</Button>
      </div>
      <p className="px-5 pb-3 text-xs text-muted">Each run makes about {listing.data?.suite.length ?? 6} model calls and uses the provider&apos;s tokens.</p>
      {listing.isPending ? <LoadingState rows={2} /> : listing.isError ? <ErrorState error={listing.error} /> : listing.data.reports.length === 0 ? (
        <EmptyState title="No evaluations yet" description="Run one before activating a new model." />
      ) : (
        <ul className="divide-y divide-border">
          {listing.data.reports.map((r) => {
            const key = `${r.provider}/${r.model}`;
            return (
              <li key={key} className="px-5 py-3">
                <button type="button" className="flex w-full items-center justify-between gap-2 text-left" onClick={() => setOpen(open === key ? null : key)} aria-expanded={open === key}>
                  <span className="min-w-0">
                    <span className="font-mono text-sm text-fg">{key}</span>
                    <span className="block text-xs text-muted">{formatDateTime(r.ranAtUtc)} · prompt {r.templateKey} {r.fingerprint.slice(0, 8)}</span>
                  </span>
                  <Badge tone={r.recommended ? 'success' : 'danger'}>{r.passed}/{r.total} passed</Badge>
                </button>
                {open === key && (
                  <ul className="mt-2 space-y-1 text-xs">
                    {r.cases.map((c) => (
                      <li key={c.id} className={c.passed ? 'text-muted' : 'text-fg'}>
                        <strong>{c.passed ? 'Pass' : 'Fail'}</strong> {c.id} ({c.language}){c.corrected ? ', after one correction' : ''}
                        {c.problems.length > 0 && `: ${c.problems.join(' ')}`}
                      </li>
                    ))}
                  </ul>
                )}
              </li>
            );
          })}
        </ul>
      )}
    </Card>
  );
}
