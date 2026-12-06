import React from 'react';

/** Skeletons mirror the shape of what is loading, so the page does not jump. */
export const Skeleton: React.FC<{ className?: string }> = ({ className = '' }) => (
  <span className={`skeleton block ${className}`} aria-hidden="true" />
);

export const SkeletonText: React.FC<{ lines?: number; className?: string }> = ({ lines = 2, className = '' }) => (
  <span className={`block space-y-2 ${className}`} aria-hidden="true">
    {Array.from({ length: lines }).map((_, i) => (
      <Skeleton key={i} className={`h-2.5 ${i === lines - 1 ? 'w-2/3' : 'w-full'}`} />
    ))}
  </span>
);

/** Loading announcement for assistive tech; the visual is the skeleton itself. */
export const LoadingLabel: React.FC<{ label: string }> = ({ label }) => (
  <span role="status" className="sr-only">
    {label}
  </span>
);

export const TableSkeleton: React.FC<{ rows?: number; columns: number; label: string }> = ({
  rows = 5,
  columns,
  label,
}) => (
  <div aria-busy="true" aria-live="polite">
    <LoadingLabel label={label} />
    <div className="divide-y divide-line/70">
      {Array.from({ length: rows }).map((_, row) => (
        <div key={row} className="flex items-center gap-4 px-4 py-3.5">
          {Array.from({ length: columns }).map((__, col) => (
            <Skeleton
              key={col}
              className={`h-3 ${col === 0 ? 'w-[22%]' : col === 1 ? 'w-[18%]' : col === 2 ? 'w-[14%]' : 'w-[12%]'}`}
            />
          ))}
        </div>
      ))}
    </div>
  </div>
);

export const ListSkeleton: React.FC<{ rows?: number; label: string }> = ({ rows = 3, label }) => (
  <div aria-busy="true" aria-live="polite" className="space-y-2.5">
    <LoadingLabel label={label} />
    {Array.from({ length: rows }).map((_, i) => (
      <div key={i} className="rounded-lg border border-line px-4 py-3.5">
        <div className="flex items-center justify-between gap-4">
          <Skeleton className="h-3 w-40" />
          <Skeleton className="h-6 w-24" />
        </div>
        <Skeleton className="mt-2.5 h-2.5 w-3/4" />
      </div>
    ))}
  </div>
);

export const MetricSkeleton: React.FC = () => (
  <div aria-busy="true" className="space-y-3">
    <Skeleton className="h-2.5 w-24" />
    <Skeleton className="h-9 w-16" />
    <Skeleton className="h-2.5 w-32" />
  </div>
);
