import { Link } from 'react-router'
import { Compass } from 'lucide-react'
import { Button, EmptyState } from '@/components/ui'

export default function NotFound() {
  return (
    <EmptyState
      icon={<Compass />}
      title="Page not found"
      description="The page you're looking for doesn't exist or has moved."
      action={<Link to="/"><Button variant="primary">Back to overview</Button></Link>}
    />
  )
}
