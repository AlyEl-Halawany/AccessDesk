/** Shared class tokens. One definition per control so screens stay consistent. */

export const fieldClass =
  'h-9 w-full rounded-md border border-line bg-surface px-2.5 text-[13px] text-ink placeholder:text-faint transition-colors hover:border-line-strong disabled:bg-sunken disabled:text-muted';

export const textareaClass =
  'w-full rounded-md border border-line bg-surface px-2.5 py-2 text-[13px] leading-relaxed text-ink placeholder:text-faint transition-colors hover:border-line-strong resize-y';

export const selectClass = `${fieldClass} pr-8 appearance-none bg-[url("data:image/svg+xml;charset=utf-8,%3Csvg xmlns='http://www.w3.org/2000/svg' width='16' height='16' viewBox='0 0 24 24' fill='none' stroke='%235c6461' stroke-width='2' stroke-linecap='round' stroke-linejoin='round'%3E%3Cpath d='m6 9 6 6 6-6'/%3E%3C/svg%3E")] bg-[length:16px] bg-[right_0.5rem_center] bg-no-repeat`;

export const labelClass = 'block text-[12px] font-medium text-ink-soft';
export const hintClass = 'text-[11.5px] leading-relaxed text-muted';

export const btnPrimary =
  'inline-flex h-9 items-center justify-center gap-1.5 rounded-md bg-accent px-3.5 text-[13px] font-medium text-white transition-colors hover:bg-accent-hover disabled:pointer-events-none disabled:opacity-45';

export const btnSecondary =
  'inline-flex h-9 items-center justify-center gap-1.5 rounded-md border border-line bg-surface px-3.5 text-[13px] font-medium text-ink-soft transition-colors hover:border-line-strong hover:bg-sunken disabled:pointer-events-none disabled:opacity-45';

export const btnGhost =
  'inline-flex h-9 items-center justify-center gap-1.5 rounded-md px-2.5 text-[13px] font-medium text-muted transition-colors hover:bg-sunken hover:text-ink disabled:pointer-events-none disabled:opacity-45';

export const btnDanger =
  'inline-flex h-9 items-center justify-center gap-1.5 rounded-md border border-danger/25 bg-danger-soft px-3.5 text-[13px] font-medium text-danger transition-colors hover:border-danger/40 disabled:pointer-events-none disabled:opacity-45';

export const btnDangerSolid =
  'inline-flex h-9 items-center justify-center gap-1.5 rounded-md bg-danger px-3.5 text-[13px] font-medium text-white transition-colors hover:brightness-95 disabled:pointer-events-none disabled:opacity-45';

export const btnApprove =
  'inline-flex h-8 items-center justify-center gap-1.5 rounded-md bg-ok px-3 text-[12.5px] font-medium text-white transition-colors hover:brightness-95 disabled:pointer-events-none disabled:opacity-45';

export const btnReject =
  'inline-flex h-8 items-center justify-center gap-1.5 rounded-md border border-danger/25 bg-surface px-3 text-[12.5px] font-medium text-danger transition-colors hover:bg-danger-soft disabled:pointer-events-none disabled:opacity-45';

export const iconBtn =
  'inline-flex h-8 w-8 shrink-0 items-center justify-center rounded-md text-muted transition-colors hover:bg-sunken hover:text-ink disabled:pointer-events-none disabled:opacity-45';

export const linkClass = 'text-accent underline-offset-2 hover:underline';

export const cardClass = 'card';

/* Tables ------------------------------------------------------------------ */

export const tableClass = 'w-full border-collapse text-left text-[13px]';

export const tableHead = 'bg-sunken';

export const thClass =
  'whitespace-nowrap border-b border-line px-4 py-2.5 text-[11px] font-semibold uppercase tracking-[0.07em] text-faint';

export const tdClass = 'border-b border-line/70 px-4 py-3 align-middle';

/** Rows that open a detail view get a visible hover and keyboard focus state. */
export const trInteractive =
  'cursor-pointer transition-colors hover:bg-sunken focus-visible:bg-sunken focus-visible:outline-none';

export const trStatic = 'transition-colors hover:bg-sunken/60';
