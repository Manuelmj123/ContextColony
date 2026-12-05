import { lazy, Suspense, type ComponentProps } from 'react'
import { Skeleton } from '@/components/ui'

// Recharts is loaded on demand (separate chunk) the first time a chart renders.
const LazyArea = lazy(() => import('./Charts').then((m) => ({ default: m.TimeSeriesArea })))
const LazyBars = lazy(() => import('./Charts').then((m) => ({ default: m.TimeSeriesBars })))
const LazyCategory = lazy(() => import('./Charts').then((m) => ({ default: m.CategoryBars })))

type AreaProps = ComponentProps<typeof LazyArea>
type BarsProps = ComponentProps<typeof LazyBars>
type CategoryProps = ComponentProps<typeof LazyCategory>

const fallback = (h = 220) => <div style={{ height: h }}><Skeleton className="h-full w-full" /></div>

export function AreaChartView(props: AreaProps) {
  return <Suspense fallback={fallback(props.height)}><LazyArea {...props} /></Suspense>
}
export function BarChartView(props: BarsProps) {
  return <Suspense fallback={fallback(props.height)}><LazyBars {...props} /></Suspense>
}
export function CategoryChartView(props: CategoryProps) {
  return <Suspense fallback={fallback(props.height ?? 160)}><LazyCategory {...props} /></Suspense>
}

export type { SeriesDef, CategoryRow } from './Charts'
