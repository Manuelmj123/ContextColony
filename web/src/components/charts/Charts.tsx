import { useId } from 'react'
import {
  Area, AreaChart, Bar, BarChart, CartesianGrid, Legend, ResponsiveContainer, Tooltip, XAxis, YAxis,
  type TooltipContentProps,
} from 'recharts'
import type { TimeSeriesPointDto } from '@/api/types'
import { fmtCompact, fmtDay } from '@/lib/utils'

// Colors come from CSS variables (validated categorical order, light & dark steps), so charts follow the theme.
export const SERIES = ['var(--series-1)', 'var(--series-2)', 'var(--series-3)', 'var(--series-4)', 'var(--series-5)', 'var(--series-6)', 'var(--series-7)', 'var(--series-8)']

const axisProps = {
  stroke: 'var(--subtle)',
  tick: { fill: 'var(--muted)', fontSize: 11 },
  tickLine: false,
  axisLine: false,
} as const

type Fmt = (v: number) => string

function ChartTooltip({ active, payload, label, format }: TooltipContentProps<number, string> & { format: Fmt }) {
  if (!active || !payload?.length) return null
  const l = typeof label === 'string' && /^\d{4}-\d{2}-\d{2}$/.test(label) ? fmtDay(label) : String(label ?? '')
  return (
    <div className="min-w-32 rounded-lg border border-border bg-surface px-3 py-2 text-xs shadow-pop">
      <div className="mb-1 font-medium text-fg">{l}</div>
      {payload.map((p) => (
        <div key={String(p.dataKey ?? p.name)} className="flex items-center justify-between gap-4">
          <span className="inline-flex items-center gap-1.5 text-muted">
            <span className="size-2 rounded-sm" style={{ background: p.color }} />
            {p.name}
          </span>
          <span className="font-medium text-fg tabular-nums">{format(Number(p.value ?? 0))}</span>
        </div>
      ))}
    </div>
  )
}

export interface SeriesDef {
  key: string
  name: string
  points: TimeSeriesPointDto[]
}

/** Merge multiple day series into recharts rows keyed by day. */
function mergeSeries(series: SeriesDef[]) {
  const map = new Map<string, Record<string, number | string>>()
  for (const s of series) for (const p of s.points) {
    const row = map.get(p.day) ?? { day: p.day }
    row[s.key] = p.value
    map.set(p.day, row)
  }
  return [...map.values()].sort((a, b) => String(a.day).localeCompare(String(b.day)))
}

export function TimeSeriesArea({ series, height = 220, format = fmtCompact, stacked }: { series: SeriesDef[]; height?: number; format?: Fmt; stacked?: boolean }) {
  const gid = useId().replace(/:/g, '')
  const data = mergeSeries(series)
  return (
    <ResponsiveContainer width="100%" height={height}>
      <AreaChart data={data} margin={{ top: 8, right: 8, bottom: 0, left: -12 }}>
        <defs>
          {series.map((s, i) => (
            <linearGradient key={s.key} id={`${gid}-${i}`} x1="0" y1="0" x2="0" y2="1">
              <stop offset="0%" stopColor={SERIES[i]} stopOpacity={0.28} />
              <stop offset="100%" stopColor={SERIES[i]} stopOpacity={0.02} />
            </linearGradient>
          ))}
        </defs>
        <CartesianGrid vertical={false} stroke="var(--grid)" />
        <XAxis dataKey="day" {...axisProps} tickFormatter={(d: string) => fmtDay(d)} minTickGap={24} />
        <YAxis {...axisProps} tickFormatter={(v: number) => fmtCompact(v)} width={48} allowDecimals={false} />
        <Tooltip cursor={{ stroke: 'var(--border-strong)', strokeWidth: 1 }} content={(p) => <ChartTooltip {...(p as TooltipContentProps<number, string>)} format={format} />} />
        {series.length > 1 && <Legend iconType="circle" iconSize={8} wrapperStyle={{ fontSize: 12, color: 'var(--muted)' }} />}
        {series.map((s, i) => (
          <Area
            key={s.key}
            type="monotone"
            dataKey={s.key}
            name={s.name}
            stackId={stacked ? 'a' : undefined}
            stroke={SERIES[i]}
            strokeWidth={2}
            fill={`url(#${gid}-${i})`}
            dot={false}
            activeDot={{ r: 4, strokeWidth: 2, stroke: 'var(--surface)' }}
            isAnimationActive={false}
          />
        ))}
      </AreaChart>
    </ResponsiveContainer>
  )
}

export function TimeSeriesBars({ series, height = 220, format = fmtCompact, stacked = true }: { series: SeriesDef[]; height?: number; format?: Fmt; stacked?: boolean }) {
  const data = mergeSeries(series)
  return (
    <ResponsiveContainer width="100%" height={height}>
      <BarChart data={data} margin={{ top: 8, right: 8, bottom: 0, left: -12 }} barCategoryGap="22%">
        <CartesianGrid vertical={false} stroke="var(--grid)" />
        <XAxis dataKey="day" {...axisProps} tickFormatter={(d: string) => fmtDay(d)} minTickGap={24} />
        <YAxis {...axisProps} tickFormatter={(v: number) => fmtCompact(v)} width={48} allowDecimals={false} />
        <Tooltip cursor={{ fill: 'var(--surface-2)' }} content={(p) => <ChartTooltip {...(p as TooltipContentProps<number, string>)} format={format} />} />
        {series.length > 1 && <Legend iconType="circle" iconSize={8} wrapperStyle={{ fontSize: 12, color: 'var(--muted)' }} />}
        {series.map((s, i) => (
          <Bar
            key={s.key}
            dataKey={s.key}
            name={s.name}
            stackId={stacked ? 'a' : undefined}
            fill={SERIES[i]}
            stroke="var(--surface)"
            strokeWidth={stacked && series.length > 1 ? 1 : 0}
            radius={!stacked || i === series.length - 1 ? [4, 4, 0, 0] : 0}
            maxBarSize={28}
            isAnimationActive={false}
          />
        ))}
      </BarChart>
    </ResponsiveContainer>
  )
}

export interface CategoryRow {
  label: string
  value: number
  detail?: string
}

/** Horizontal bars for ranked categories (e.g. MCP tool usage). Single series => single hue, no legend. */
export function CategoryBars({ rows, height, format = fmtCompact, name = 'Count' }: { rows: CategoryRow[]; height?: number; format?: Fmt; name?: string }) {
  const h = height ?? Math.max(120, rows.length * 30 + 24)
  return (
    <ResponsiveContainer width="100%" height={h}>
      <BarChart data={rows} layout="vertical" margin={{ top: 4, right: 16, bottom: 0, left: 8 }} barCategoryGap="28%">
        <CartesianGrid horizontal={false} stroke="var(--grid)" />
        <XAxis type="number" {...axisProps} tickFormatter={(v: number) => fmtCompact(v)} allowDecimals={false} />
        <YAxis type="category" dataKey="label" {...axisProps} width={170} tick={{ fill: 'var(--fg)', fontSize: 11.5, fontFamily: 'var(--font-mono)' }} />
        <Tooltip cursor={{ fill: 'var(--surface-2)' }} content={(p) => <ChartTooltip {...(p as TooltipContentProps<number, string>)} format={format} />} />
        <Bar dataKey="value" name={name} fill={SERIES[0]} radius={[0, 4, 4, 0]} maxBarSize={18} isAnimationActive={false} />
      </BarChart>
    </ResponsiveContainer>
  )
}
