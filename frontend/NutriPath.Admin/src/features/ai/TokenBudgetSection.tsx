import { useQuery } from '@tanstack/react-query';
import { Calculator, Gauge, Layers, Zap } from 'lucide-react';
import { api, qs } from '@/api/client';
import { Card, ErrorState, LoadingState } from '@/components/ui';
import { StatCard } from '@/components/data';
import { number } from '@/lib/utils';

type Avg = number | null;

export interface TokenUsage {
  from: string; to: string;
  totals: { requests: number; modelCalls: number; answeredWithoutModel: number; tokens: number; reasoningTokens: number; extraTokens: number; requestsWithExtraCalls: number; overflowEvents: number; estimatedCostUsd: number };
  byTask: {
    task: string; requests: number; avgTotalTokens: number; avgInputTokens: Avg; avgOutputTokens: Avg; avgReasoningTokens: Avg; avgEstimatedInputTokens: Avg; avgBudgetTokens: Avg;
    avgParts: { system: Avg; question: Avg; structured: Avg; knowledge: Avg; history: Avg; tools: Avg };
    overflowEvents: number; extraTokens: number; avgLatencyMs: number; estimatedCostUsd: number;
  }[];
  byModel: { provider: string; model: string; requests: number; tokens: number; avgLatencyMs: number; estimatedCostUsd: number }[];
  estimateAccuracy: { counting: string; requests: number; medianActualToEstimate: number; maxActualToEstimate: number; underestimated: number }[];
  overflowActions: { action: string; requests: number }[];
  refused: { outcome: string; requests: number }[];
  limits: { task: string; totalTokens: number; outputTokens: number; historyTokens: number; knowledgeTokens: number; maxKnowledgeChunks: number }[];
  note: string;
}

const PARTS = ['system', 'question', 'structured', 'knowledge', 'history', 'tools'] as const;
const PART_LABEL: Record<(typeof PARTS)[number], string> = { system: 'Rules', question: 'Question', structured: 'User data', knowledge: 'Knowledge', history: 'History', tools: 'Tools' };
const n = (v: Avg) => (v === null ? '—' : number(v));
const COUNTING_LABEL: Record<string, string> = { o200k: 'Exact (o200k)', estimate: 'Estimate', unknown: 'Unknown' };

/**
 * Token budgets by task. Provider-reported figures (measured) and NutriPath's own pre-send
 * counts (exact for o200k, otherwise estimated) are labelled separately; no content is shown.
 */
export default function TokenBudgetSection({ from, to }: { from: string; to: string }) {
  const query = useQuery({ queryKey: ['ai-token-usage', from, to], queryFn: () => api<TokenUsage>(`/api/admin/ai/token-usage${qs({ from, to })}`), placeholderData: (p) => p });
  if (query.isPending) return <LoadingState rows={4} />;
  if (query.isError) return <ErrorState error={query.error} onRetry={() => void query.refetch()} />;
  const t = query.data;
  const refused = t.refused.reduce((sum, r) => sum + r.requests, 0);
  return (
    <section aria-labelledby="token-budgets" className="space-y-4">
      <h2 id="token-budgets" className="text-base font-semibold text-fg">Token budgets</h2>
      <div className="grid grid-cols-1 gap-4 sm:grid-cols-2 xl:grid-cols-4">
        <StatCard label="Model calls" value={number(t.totals.modelCalls)} icon={<Zap className="h-4 w-4" />}
          hint={`${number(t.totals.answeredWithoutModel)} answered without a model · ${number(t.totals.requestsWithExtraCalls)} needed extra calls`} />
        <StatCard label="Reasoning tokens (measured)" value={number(t.totals.reasoningTokens)} tone="info" icon={<Calculator className="h-4 w-4" />}
          hint={`${number(t.totals.extraTokens)} tokens on rewrites, planning and retries`} />
        <StatCard label="Budget overflows" value={number(t.totals.overflowEvents)} tone="warning" icon={<Layers className="h-4 w-4" />}
          hint="Requests trimmed to fit their budget" />
        <StatCard label="Refused" value={number(refused)} tone="danger" icon={<Gauge className="h-4 w-4" />}
          hint={t.refused.length ? t.refused.map((r) => `${r.outcome} ${number(r.requests)}`).join(' · ') : 'No budget, quota or rate refusals'} />
      </div>

      <Card className="overflow-x-auto p-4">
        <p className="text-sm font-medium text-fg">By task</p>
        <p className="mb-3 text-xs text-muted">Input, output and reasoning are reported by the provider. Counted input and the per-part split are NutriPath&apos;s own count before sending.</p>
        {t.byTask.length === 0 ? <p className="text-xs text-muted">No successful requests in this range.</p> : (
          <table className="w-full text-left text-xs">
            <thead className="text-muted">
              <tr>
                <th className="py-1 pr-3 font-medium">Task</th>
                <th className="py-1 pr-3 font-medium">Requests</th>
                <th className="py-1 pr-3 font-medium">Avg input (measured)</th>
                <th className="py-1 pr-3 font-medium">Avg input (counted)</th>
                <th className="py-1 pr-3 font-medium">Avg output</th>
                <th className="py-1 pr-3 font-medium">Avg reasoning</th>
                <th className="py-1 pr-3 font-medium">Budget</th>
                {PARTS.map((p) => <th key={p} className="py-1 pr-3 font-medium">{PART_LABEL[p]}</th>)}
                <th className="py-1 pr-3 font-medium">Overflows</th>
              </tr>
            </thead>
            <tbody className="tabular-nums text-fg">
              {t.byTask.map((row) => (
                <tr key={row.task} className="border-t border-border">
                  <td className="py-1.5 pr-3 font-medium">{row.task}</td>
                  <td className="py-1.5 pr-3">{number(row.requests)}</td>
                  <td className="py-1.5 pr-3">{n(row.avgInputTokens)}</td>
                  <td className="py-1.5 pr-3">{n(row.avgEstimatedInputTokens)}</td>
                  <td className="py-1.5 pr-3">{n(row.avgOutputTokens)}</td>
                  <td className="py-1.5 pr-3">{n(row.avgReasoningTokens)}</td>
                  <td className="py-1.5 pr-3">{n(row.avgBudgetTokens)}</td>
                  {PARTS.map((p) => <td key={p} className="py-1.5 pr-3">{n(row.avgParts[p])}</td>)}
                  <td className="py-1.5 pr-3">{number(row.overflowEvents)}</td>
                </tr>
              ))}
            </tbody>
          </table>
        )}
      </Card>

      <div className="grid grid-cols-1 gap-4 md:grid-cols-2">
        <Card className="p-4">
          <p className="text-sm font-medium text-fg">Count accuracy</p>
          <p className="mb-3 text-xs text-muted">Provider-reported input ÷ NutriPath&apos;s count. Above 1 means the count was too low.</p>
          {t.estimateAccuracy.length === 0 ? <p className="text-xs text-muted">No requests with both figures yet.</p> : (
            <ul className="space-y-1.5 text-xs">
              {t.estimateAccuracy.map((a) => (
                <li key={a.counting} className="flex justify-between gap-3">
                  <span className="text-fg">{COUNTING_LABEL[a.counting] ?? a.counting}</span>
                  <span className="tabular-nums text-muted">median {a.medianActualToEstimate.toFixed(2)} · max {a.maxActualToEstimate.toFixed(2)} · {number(a.underestimated)} of {number(a.requests)} under</span>
                </li>
              ))}
            </ul>
          )}
        </Card>
        <Card className="p-4">
          <p className="mb-3 text-sm font-medium text-fg">What was trimmed to fit</p>
          {t.overflowActions.length === 0 ? <p className="text-xs text-muted">Nothing had to be trimmed.</p> : (
            <ul className="space-y-1.5 text-xs">
              {t.overflowActions.map((a) => (
                <li key={a.action} className="flex justify-between gap-3"><span className="text-fg">{a.action}</span><span className="tabular-nums text-muted">{number(a.requests)}</span></li>
              ))}
            </ul>
          )}
        </Card>
      </div>

      <Card className="overflow-x-auto p-4">
        <p className="mb-3 text-sm font-medium text-fg">Configured limits (tokens)</p>
        <table className="w-full text-left text-xs">
          <thead className="text-muted">
            <tr>{['Task', 'Total', 'Output', 'History', 'Knowledge', 'Max sources'].map((h) => <th key={h} className="py-1 pr-3 font-medium">{h}</th>)}</tr>
          </thead>
          <tbody className="tabular-nums text-fg">
            {t.limits.map((l) => (
              <tr key={l.task} className="border-t border-border">
                <td className="py-1.5 pr-3 font-medium">{l.task}</td>
                <td className="py-1.5 pr-3">{number(l.totalTokens)}</td>
                <td className="py-1.5 pr-3">{number(l.outputTokens)}</td>
                <td className="py-1.5 pr-3">{number(l.historyTokens)}</td>
                <td className="py-1.5 pr-3">{number(l.knowledgeTokens)}</td>
                <td className="py-1.5 pr-3">{number(l.maxKnowledgeChunks)}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </Card>
      <p className="text-xs text-muted">{t.note}</p>
    </section>
  );
}
