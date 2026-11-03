import type { StorybookConfig } from '@storybook/react-vite';
import react from '@vitejs/plugin-react';

// One local Storybook for both web UIs and the future @idnet/ui kit
// (plan #52, https://github.com/idchrono/id-network/issues/52). Local dev tool
// only: nothing published, no CI. Config is hand-written on purpose —
// `storybook init` would patch the apps' own vite.config.ts / package.json,
// which must stay untouched.
const config: StorybookConfig = {
  framework: {
    name: '@storybook/react-vite',
    options: {},
  },
  stories: [
    // @idnet/ui primitives (ui/… titles) live here; the app globs light up with
    // the Client UI / Server UI stories from plan #52 task 05 onward.
    '../packages/ui/src/**/*.stories.@(ts|tsx)',
    '../src/IdNet.Client.Core/Web/ui/src/**/*.stories.@(ts|tsx)',
    '../src/IdNet.Server/Web/ui/src/**/*.stories.@(ts|tsx)',
  ],
  viteFinal: async (viteConfig) => {
    // Compile JSX in stories: there is no root vite.config.ts for
    // @storybook/react-vite to pick the React plugin up from, so add the same
    // @vitejs/plugin-react version the two apps use (hoisted by npm).
    viteConfig.plugins ??= [];
    viteConfig.plugins.push(react());
    return viteConfig;
  },
};

export default config;
