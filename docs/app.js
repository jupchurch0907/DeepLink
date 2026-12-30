(() => {
  const root = document.documentElement;
  const announcer = document.getElementById("live-announcer");

  function announce(message) {
    if (!announcer) return;
    announcer.textContent = "";
    window.setTimeout(() => {
      announcer.textContent = message;
    }, 30);
  }

  // 1. Theme switcher (dark default for cosmic DeepLink aesthetic, persisted only on user toggle)
  const themeToggle = document.getElementById("theme-toggle");
  const savedTheme = (() => {
    try {
      return window.localStorage.getItem("deeplink-theme");
    } catch {
      return null;
    }
  })();

  function applyTheme(theme) {
    root.dataset.theme = theme;
    if (!themeToggle) return;
    const isLight = theme === "light";
    themeToggle.setAttribute("aria-pressed", String(isLight));
    themeToggle.setAttribute(
      "aria-label",
      isLight ? "Switch to dark theme" : "Switch to light theme"
    );
  }

  if (savedTheme === "light" || savedTheme === "dark") {
    applyTheme(savedTheme);
  } else {
    applyTheme("dark");
  }

  themeToggle?.addEventListener("click", () => {
    const next = root.dataset.theme === "light" ? "dark" : "light";
    applyTheme(next);
    try {
      window.localStorage.setItem("deeplink-theme", next);
    } catch {
      // Ignore storage failures in restricted contexts
    }
    announce(`Switched to ${next} theme.`);
  });

  // 2. Interactive Monitor Frame Showcase
  const showcase = document.getElementById("monitor-showcase");
  const hudText = document.getElementById("hud-text");
  const cursorPill = document.getElementById("cursor-pill");
  const stageCaption = document.getElementById("stage-caption");
  const stateButtons = Array.from(document.querySelectorAll("[data-state-btn]"));
  const gridToggle = document.getElementById("grid-toggle");
  const coordGrid = document.getElementById("monitor-coord-grid");
  const motionToggle = document.getElementById("motion-toggle");

  const STATE_COPY = {
    active: {
      hud: "DeepLink Active • Step 2 of 3 • Press ESC to stop",
      pill: "Verifying 2 of 3",
      caption:
        "Active sessions surround your target monitor with a capture-excluded gradient border, adaptive glowing cursor, and secret-redacted step progress."
    },
    paused: {
      hud: "Your Turn • Observation suspended • Enter credentials or approve",
      pill: "Paused",
      caption:
        "Warm amber Your Turn state restores your Windows cursor, suspends background screen observation, and waits for your explicit resume."
    },
    observer: {
      hud: "Observer Mode • Read-only screen viewing & highlights",
      pill: "Highlighting [14]",
      caption:
        "Teal Observer Mode blocks clicks, keystrokes, and app launches at the host level while allowing screen reading and callouts."
    },
    esc: {
      hud: "Stopped by ESC • Automation halted & cursor restored",
      pill: "Halted",
      caption:
        "Pressing physical ESC triggers the global WH_KEYBOARD_LL kill-switch, immediately halting input and restoring Windows control."
    }
  };

  function setMonitorState(state) {
    if (!showcase || !STATE_COPY[state]) return;
    showcase.dataset.state = state;
    const copy = STATE_COPY[state];
    if (hudText) hudText.textContent = copy.hud;
    if (cursorPill) cursorPill.textContent = copy.pill;
    if (stageCaption) stageCaption.textContent = copy.caption;

    for (const btn of stateButtons) {
      btn.setAttribute("aria-pressed", String(btn.dataset.stateBtn === state));
    }
  }

  for (const btn of stateButtons) {
    btn.addEventListener("click", () => {
      const state = btn.dataset.stateBtn;
      if (!state) return;
      setMonitorState(state);
      announce(`Previewing DeepLink ${btn.textContent.trim()} frame state.`);
    });
  }

  gridToggle?.addEventListener("click", () => {
    const currentlyShown = gridToggle.getAttribute("aria-pressed") === "true";
    const nextShown = !currentlyShown;
    gridToggle.setAttribute("aria-pressed", String(nextShown));
    if (coordGrid) {
      coordGrid.dataset.hidden = String(!nextShown);
    }
    announce(nextShown ? "100px precision grid overlay shown." : "100px precision grid overlay hidden.");
  });

  if (motionToggle && showcase) {
    const reducedMotionQuery = window.matchMedia("(prefers-reduced-motion: reduce)");

    function syncMotionButton() {
      const paused = showcase.dataset.motion === "paused" || reducedMotionQuery.matches;
      motionToggle.textContent = paused ? "Play Motion" : "Pause Motion";
      motionToggle.disabled = reducedMotionQuery.matches;
    }

    syncMotionButton();
    reducedMotionQuery.addEventListener("change", syncMotionButton);

    motionToggle.addEventListener("click", () => {
      const isPaused = showcase.dataset.motion === "paused";
      showcase.dataset.motion = isPaused ? "running" : "paused";
      syncMotionButton();
      announce(isPaused ? "Preview motion resumed." : "Preview motion paused.");
    });
  }

  // 3. Accessible Installation Tabs (supports selection-follows-focus + hidden="until-found" beforematch)
  const tablist = document.querySelector(".tablist");
  const tabs = Array.from(document.querySelectorAll('.tablist [role="tab"]'));
  const panels = tabs
    .map((tab) => document.getElementById(tab.dataset.panel || ""))
    .filter(Boolean);

  function selectTab(targetTab, { moveFocus = false } = {}) {
    for (const tab of tabs) {
      const isSelected = tab === targetTab;
      tab.setAttribute("aria-selected", String(isSelected));
      tab.tabIndex = isSelected ? 0 : -1;
      tab.toggleAttribute("focusgroupstart", isSelected);

      const panel = document.getElementById(tab.dataset.panel || "");
      if (panel) {
        if (isSelected) {
          panel.removeAttribute("hidden");
        } else {
          panel.hidden = "until-found";
        }
      }
    }

    targetTab.scrollIntoView({ block: "nearest", inline: "nearest" });
    if (moveFocus) {
      targetTab.focus();
    }
  }

  for (const tab of tabs) {
    tab.addEventListener("click", () => selectTab(tab));
  }

  tablist?.addEventListener("keydown", (event) => {
    const currentIndex = tabs.indexOf(document.activeElement);
    if (currentIndex === -1) return;

    let nextIndex = null;
    if (event.key === "ArrowRight") {
      nextIndex = (currentIndex + 1) % tabs.length;
    } else if (event.key === "ArrowLeft") {
      nextIndex = (currentIndex - 1 + tabs.length) % tabs.length;
    } else if (event.key === "Home") {
      nextIndex = 0;
    } else if (event.key === "End") {
      nextIndex = tabs.length - 1;
    }

    if (nextIndex !== null) {
      event.preventDefault();
      selectTab(tabs[nextIndex], { moveFocus: true });
    }
  });

  // Sync tab selection when browser Find-in-Page matches text inside a hidden="until-found" panel
  for (const panel of panels) {
    panel.addEventListener("beforematch", () => {
      const matchingTab = tabs.find((tab) => tab.dataset.panel === panel.id);
      if (matchingTab) {
        selectTab(matchingTab);
      }
    });
  }

  // 4. Copy-to-Clipboard buttons for PowerShell install & uninstall blocks
  const copyButtons = Array.from(document.querySelectorAll(".copy-button[data-copy-target]"));

  async function copyText(text) {
    if (navigator.clipboard && window.isSecureContext) {
      await navigator.clipboard.writeText(text);
      return;
    }
    const helper = document.createElement("textarea");
    helper.value = text;
    helper.setAttribute("readonly", "");
    helper.style.position = "fixed";
    helper.style.opacity = "0";
    document.body.appendChild(helper);
    helper.select();
    document.execCommand("copy");
    helper.remove();
  }

  for (const button of copyButtons) {
    let resetTimer = null;
    button.addEventListener("click", async () => {
      const targetId = button.dataset.copyTarget;
      const codeEl = targetId ? document.getElementById(targetId) : null;
      if (!codeEl) return;

      const labelEl = button.querySelector("span") || button;
      try {
        await copyText(codeEl.textContent || "");
        labelEl.textContent = "Copied";
        announce("Command copied to clipboard.");
        if (resetTimer) window.clearTimeout(resetTimer);
        resetTimer = window.setTimeout(() => {
          labelEl.textContent = "Copy";
        }, 1800);
      } catch {
        labelEl.textContent = "Failed";
        announce("Could not copy command automatically.");
      }
    });
  }
})();
