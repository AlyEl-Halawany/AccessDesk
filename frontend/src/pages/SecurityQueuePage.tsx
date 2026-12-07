import React, { useMemo, useState } from 'react';
import { useSecurityQueue } from '../api/hooks';
import type { RiskBand, SecurityQueueItem } from '../api/types';
import { Badge, Empty, Kv, Notice, PageHead, SectionHead, Skeleton } from '../components/kit';
import { formatDate, formatRelative } from '../lib/format';
import { useListKeys } from '../shell/useListKeys';
import s from '../styles/ui.module.css';
import f from './SecurityQueuePage.module.css';

const BANDS: RiskBand[] = ['Critical', 'High', 'Moderate', 'Low'];

const bandTone = (band: RiskBand) => (band === 'Critical' ? 'alert' : band === 'High' ? 'warn' : band === 'Moderate' ? 'neutral' : 'ok');

const bandClass = (band: RiskBand) => (band === 'Critical' ? s.rowFigAlert : band === 'High' ? s.rowFigWarn : '');

/**
 * The security administrator's queue, ordered by risk rather than by age.
 *
 * Every score on this page is arithmetic the reader can check: the panel shows the five inputs,
 * the points each one contributed, and the total, and those points are the score. Nothing here is
 * a number without its reason, and no explanation lives in a tooltip.
 */
export const SecurityQueuePage: React.FC = () => {
  const [band, setBand] = useState<RiskBand | null>(null);
  const { data, isLoading } = useSecurityQueue({ limit: 200, band: band ?? undefined });
  const [index, setIndex] = useState(0);

  const items = useMemo(() => data?.items ?? [], [data]);
  const keys = useListKeys(items.length, (i) => setIndex(i));
  const selected: SecurityQueueItem | undefined = items[Math.min(keys.index, Math.max(0, items.length - 1))];

  const counts = useMemo(() => {
    const byBand: Record<string, number> = { Critical: 0, High: 0, Moderate: 0, Low: 0 };
    for (const item of items) byBand[item.band] = (byBand[item.band] ?? 0) + 1;
    return byBand;
  }, [items]);

  const thresholds = data?.thresholds;

  return (
    <div className={s.page} data-testid="security-queue">
      <PageHead
        docket={['Governance', 'Security queue']}
        title="Security queue"
        standfirst="Every standing grant and every flagged request, ordered by what most needs a decision. The score is five weighted inputs and nothing else."
        aside={
          <>
            <b>{data?.considered ?? 0} considered</b>
            <span>{data?.returned ?? 0} shown</span>
          </>
        }
      />

      <div style={{ paddingTop: 'var(--s4)' }}>
        <div className={f.filters} data-testid="queue-band-filter">
          <button
            type="button"
            className={`${s.btnSmall} ${band === null ? f.filterOn : ''}`}
            onClick={() => {
              setBand(null);
              setIndex(0);
            }}
            data-testid="queue-band-all"
          >
            All {data?.considered ?? 0}
          </button>
          {BANDS.map((value) => (
            <button
              key={value}
              type="button"
              className={`${s.btnSmall} ${band === value ? f.filterOn : ''}`}
              onClick={() => {
                setBand(band === value ? null : value);
                setIndex(0);
              }}
              data-testid={`queue-band-${value.toLowerCase()}`}
            >
              {value} {counts[value] ?? 0}
            </button>
          ))}
        </div>
      </div>

      <div className={s.split} style={{ paddingTop: 'var(--s4)' }}>
        <div className={s.splitList}>
          {isLoading ? (
            <Skeleton lines={6} />
          ) : items.length === 0 ? (
            <Empty title="Nothing is standing out.">Grants and flagged requests appear here as soon as one exists.</Empty>
          ) : (
            <section className={s.section}>
              <SectionHead title="Ranked by risk" count={items.length} />
              <div className={s.list}>
                {items.map((item, position) => {
                  const active = item.requestId === selected?.requestId;
                  return (
                    <button
                      key={`${item.kind}-${item.requestId}`}
                      type="button"
                      className={`${s.row} ${s.rowWide} ${active ? s.rowSelected : ''}`}
                      onClick={() => setIndex(position)}
                      onFocus={() => setIndex(position)}
                      data-testid={`queue-row-${item.requestId}`}
                    >
                      <span className={s.gut}>{active ? '▸' : ''}</span>
                      <span className={s.rowMain}>
                        <span className={s.rowName}>
                          <b>{item.employeeName}</b>
                          <i>
                            {item.applicationName} · {item.level}
                          </i>
                        </span>
                        <span className={s.rowSub}>
                          {item.kind === 'SodFlag' ? 'flagged request' : 'standing grant'} ·{' '}
                          {item.daysToExpiry === null ? 'no expiry' : `lapses in ${item.daysToExpiry}d`} ·{' '}
                          {item.daysSinceLastActivity}d idle
                        </span>
                      </span>
                      <span className={s.rowMeta}>
                        <Badge tone={bandTone(item.band)}>{item.band}</Badge>
                      </span>
                      <span className={`${s.rowFig} ${bandClass(item.band)}`}>{item.score}</span>
                      <span className={s.rowKey}>⏎</span>
                    </button>
                  );
                })}
              </div>
            </section>
          )}
        </div>

        <aside className={s.splitPanel}>
          {selected ? (
            <div className={s.panel} data-testid="queue-panel">
              <p className={`${s.panelEyebrow} ${selected.band === 'Critical' || selected.band === 'High' ? '' : s.panelEyebrowQuiet}`}>
                <span className={s.dot} aria-hidden="true" />
                {selected.kind === 'SodFlag' ? 'Flagged request' : 'Standing grant'} · {selected.band}
              </p>
              <h2 className={s.panelTitle}>{selected.employeeName}</h2>
              <p className={s.panelSub}>
                {selected.applicationName} · {selected.level}
              </p>

              <div className={s.panelRule} />
              <Kv
                rows={[
                  ['Status', selected.status],
                  ['Expires', selected.expiresAt ? formatDate(selected.expiresAt) : 'never'],
                  ['Days to expiry', selected.daysToExpiry === null ? 'none' : String(selected.daysToExpiry)],
                  ['Days since activity', String(selected.daysSinceLastActivity)],
                  ['Separation of duties', selected.sodSeverity],
                  ['Request', `#${selected.requestId}`],
                ]}
              />

              <div className={s.panelRule} />
              <p className={s.panelLabel}>Why this score</p>
              <div className={f.factors} data-testid="queue-factors">
                {selected.factors.map((factor) => (
                  <div className={f.factor} key={factor.key} data-testid={`queue-factor-${factor.key}`}>
                    <span className={f.factorLabel}>{factor.label}</span>
                    <span className={f.factorPoints} data-testid={`queue-factor-points-${factor.key}`}>
                      +{factor.points}
                    </span>
                    <span className={f.factorInput}>
                      {factor.input} · weight {factor.weight}
                    </span>
                    <span className={f.factorWeight}>{Math.round(factor.normalized * 100)}%</span>
                    <p className={f.factorNote}>{factor.explanation}</p>
                  </div>
                ))}
                <div className={f.factorTotal}>
                  <span className={s.panelLabel}>
                    Total
                    {thresholds && (
                      <>
                        {' '}
                        · critical {thresholds.critical}, high {thresholds.high}, moderate {thresholds.moderate}
                      </>
                    )}
                  </span>
                  <span className={f.factorTotalValue} data-testid="queue-score">
                    {selected.score}
                    <span className={s.faint}> / {thresholds?.totalWeight ?? 100}</span>
                  </span>
                </div>
              </div>

              <div className={s.panelRule} />
              <p className={s.panelBody}>
                The score is the sum of the five point values above. Changing a grant's level, its expiry, the person's activity or
                the boundary it crosses changes the inputs, not the arithmetic.
              </p>
              <p className={s.panelFoot}>Queue generated {formatRelative(data?.generatedAt)}</p>
            </div>
          ) : (
            <div className={s.panel}>
              <p className={s.labelText}>Record</p>
              <p className={s.panelBody} style={{ marginTop: 'var(--s3)' }}>
                Select an item to read why it is where it is.
              </p>
            </div>
          )}
        </aside>
      </div>

      {band !== null && items.length === 0 && !isLoading && (
        <div style={{ marginTop: 'var(--s4)' }}>
          <Notice tone="neutral" title={`Nothing in the ${band} band`}>
            Clear the filter to see the whole queue.
          </Notice>
        </div>
      )}
    </div>
  );
};
