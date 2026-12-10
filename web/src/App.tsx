import { Layout } from '@/components/Layout'
import { useLocation } from '@/lib/router'
import { Desync } from '@/pages/Desync'
import { Overview } from '@/pages/Overview'
import { Setup } from '@/pages/Setup'
import { Snapshots } from '@/pages/Snapshots'
import { Weapons } from '@/pages/Weapons'

function Page({ pathname }: { pathname: string }) {
  switch (pathname) {
    case '/desync':
      return <Desync />
    case '/weapons':
      return <Weapons />
    case '/snapshots':
      return <Snapshots />
    case '/setup':
      return <Setup />
    default:
      return <Overview />
  }
}

export function App() {
  const { pathname } = useLocation()
  return (
    <Layout>
      <Page pathname={pathname} />
    </Layout>
  )
}
