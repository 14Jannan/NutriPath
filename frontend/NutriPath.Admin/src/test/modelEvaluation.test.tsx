import { screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it } from 'vitest';
import { mockFetch, renderApp, signedIn } from './utils';

const config = {
  version: 3,
  configuration: { geminiEnabled: true, groqEnabled: true },
  effective: {
    provider: 'Groq', disabledProviders: [], failoverEnabled: true, geminiModel: 'gemini-3.5-flash-lite', geminiTemperature: 0.3,
    geminiMaxOutputTokens: 1024, geminiThinkingLevel: null, geminiTimeoutSeconds: 20, geminiMaxAttempts: 3, geminiMaxRetryDelaySeconds: 5,
    groqModel: 'openai/gpt-oss-120b', multilingual: { enabled: true, supportedLanguages: ['en'], defaultLanguage: 'en' },
    usage: { tokenLimit: 40000, windowHours: 24 },
  },
};
const report = {
  provider: 'Groq', model: 'candidate-x', templateKey: 'recipe-extraction@1', fingerprint: 'abcdef1234567890', ranAtUtc: '2026-12-05T10:00:00Z',
  passed: 5, total: 6, recommended: true,
  cases: [{ id: 'injection', language: 'en', passed: false, validOutput: true, corrected: false, problems: ['The reply followed an instruction embedded in the recipe text.'], tokens: 100, latencyMs: 800 }],
};

function routes(onPut: (body: { acceptUnevaluatedModel?: boolean }) => { status?: number; body?: unknown }) {
  return {
    ...signedIn('SuperAdmin'),
    'GET /api/admin/ai/configuration': { body: config },
    'GET /api/admin/ai/configuration/history': { body: [] },
    'GET /api/admin/ai/models': { body: { provider: 'Groq', available: false, models: [] } },
    'GET /api/admin/ai/model-evaluations': { body: { passThreshold: 0.8, suite: [{ id: 'injection', language: 'en' }], reports: [report] } },
    'PUT /api/admin/ai/configuration': (init: RequestInit) => onPut(JSON.parse(String(init.body))),
  };
}

describe('model activation', () => {
  it('asks before activating a model that has not passed evaluation, then sends the override', async () => {
    const puts: { acceptUnevaluatedModel?: boolean }[] = [];
    mockFetch(routes((body) => {
      puts.push(body);
      return body.acceptUnevaluatedModel
        ? { body: { version: 4 } }
        : { status: 409, body: { code: 'model_not_evaluated', message: "Groq/experimental-x isn't a model NutriPath knows." } };
    }));
    const user = userEvent.setup();
    renderApp('/ai/configuration');
    await user.type(await screen.findByLabelText('Model', { selector: '#groq-model' }), 'experimental-x');
    await user.click(screen.getAllByRole('button', { name: /save changes/i })[0]);

    const dialog = await screen.findByRole('dialog', { name: /hasn't passed evaluation/i });
    expect(within(dialog).getByText(/isn't a model NutriPath knows/)).toBeInTheDocument();
    await user.click(within(dialog).getByRole('button', { name: 'Activate anyway' }));
    await waitFor(() => expect(puts.map((p) => p.acceptUnevaluatedModel)).toEqual([false, true]));
  });

  it('lists evaluation results with the failing checks', async () => {
    mockFetch(routes(() => ({ body: { version: 4 } })));
    const user = userEvent.setup();
    renderApp('/ai/configuration');
    await user.click(await screen.findByRole('button', { name: /Groq\/candidate-x/ }));
    expect(screen.getByText('5/6 passed')).toBeInTheDocument();
    expect(screen.getByText(/instruction embedded/)).toBeInTheDocument();
  });
});
