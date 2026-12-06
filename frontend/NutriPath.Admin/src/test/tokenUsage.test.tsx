import { screen } from '@testing-library/react';
import { describe, expect, it } from 'vitest';
import { mockFetch, renderApp, signedIn } from './utils';

const usage = {
  from: '2026-11-07', to: '2026-12-06',
  totals: { requests: 0, succeeded: 0, failed: 0, rateLimited: 0, notPermitted: 0, validationFallbacks: 0, insufficientEvidence: 0, tokens: 0, inputTokens: 0, outputTokens: 0, latencyP50Ms: null, latencyP95Ms: null, retrievalP50Ms: null, estimatedCostUsd: 0, distinctUsers: 0 },
  byDay: [], byProvider: [], byModel: [], byLanguage: [], byOutcome: [], costNote: '',
};
const tokenUsage = {
  from: '2026-11-07', to: '2026-12-06',
  totals: { requests: 3, modelCalls: 3, answeredWithoutModel: 1, tokens: 5200, reasoningTokens: 640, extraTokens: 900, requestsWithExtraCalls: 1, overflowEvents: 1, estimatedCostUsd: 0.0012 },
  byTask: [{
    task: 'general-rag', requests: 2, avgTotalTokens: 2600, avgInputTokens: 2100, avgOutputTokens: 500, avgReasoningTokens: 320, avgEstimatedInputTokens: 2087, avgBudgetTokens: 5500,
    avgParts: { system: 1100, question: 20, structured: 300, knowledge: 600, history: null, tools: null }, overflowEvents: 1, extraTokens: 900, avgLatencyMs: 1200, estimatedCostUsd: 0.001,
  }],
  byModel: [],
  estimateAccuracy: [{ counting: 'o200k', requests: 2, medianActualToEstimate: 1.004, maxActualToEstimate: 1.01, underestimated: 2 }],
  overflowActions: [{ action: 'left out 2 lower-ranked knowledge sources to fit the budget', requests: 1 }],
  refused: [{ outcome: 'BudgetExceeded', requests: 2 }],
  limits: [{ task: 'general-rag', totalTokens: 5500, outputTokens: 800, historyTokens: 500, knowledgeTokens: 1400, maxKnowledgeChunks: 4 }],
  note: 'Input, output and reasoning tokens are reported by the provider.',
};

describe('token budgets on the AI usage page', () => {
  it('separates measured and counted tokens and lists trims, refusals and limits', async () => {
    mockFetch({ ...signedIn('SuperAdmin'), 'GET /api/admin/ai/usage': { body: usage }, 'GET /api/admin/ai/token-usage': { body: tokenUsage } });
    renderApp('/ai/usage');

    expect(await screen.findByRole('heading', { name: 'Token budgets' })).toBeInTheDocument();
    expect(screen.getByRole('columnheader', { name: 'Avg input (measured)' })).toBeInTheDocument();
    expect(screen.getByRole('columnheader', { name: 'Avg input (counted)' })).toBeInTheDocument();
    expect(screen.getByText('2,087')).toBeInTheDocument();
    expect(screen.getByText(/Exact \(o200k\)/)).toBeInTheDocument();
    expect(screen.getByText(/left out 2 lower-ranked knowledge sources/)).toBeInTheDocument();
    expect(screen.getByText(/BudgetExceeded 2/)).toBeInTheDocument();
    expect(screen.getByText(/1 answered without a model/)).toBeInTheDocument();
  });
});
