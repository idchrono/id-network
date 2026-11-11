import type { Decorator, Preview } from "@storybook/react-vite";
import "@idnet/ui/themes.css"; // the token home renders every story themed (dark default, light via OS or data-theme)
import "@idnet/ui/ui.css"; // the shared component rules the ui/* stories exercise
import "@idnet/ui/responsive.css"; // the zone contract too (plan #125): stories can be resized below 600 px and show the compact collapse

// Stylesheet order in Storybook mirrors the apps' entries: @idnet/ui/themes.css → @idnet/ui/ui.css →
// each app's own stylesheet. Today's stories are @idnet/ui primitives, so the two imports above are
// all there is; when Client UI / Server UI stories arrive (task 05+) add that app's stylesheets AFTER
// these and never two apps' legacy stylesheets in one document — they share 19 class names with
// different rules, the collision the CSS migration removes (plan risk note).
// https://github.com/idchrono/id-network/issues/52

// Toolbar theme switcher (globals → radio, options below): "system" renders NO data-theme attribute
// so themes.css follows the OS prefers-color-scheme; "dark"/"light" pin it on the wrapper div —
// themes.css flips tokens on ANY element carrying data-theme, subtree included.
const withTheme: Decorator = (Story, context) => {
  const theme = context.globals.theme;
  const pinned = theme === "dark" || theme === "light" ? { "data-theme": theme } : {};
  return (
    <div {...pinned} style={{ background: "var(--bg)", color: "var(--text)", minHeight: "100vh" }}>
      <Story />
    </div>
  );
};

const preview: Preview = {
  parameters: {
    initialGlobals: { theme: "system" },
  },
  globals: {
    theme: {
      description: "Colour theme: dark/light pin the story subtree via data-theme, system follows the OS",
      control: { type: "radio" },
      options: ["system", "dark", "light"],
    },
  },
  decorators: [withTheme],
};

export default preview;
