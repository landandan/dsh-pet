'use strict';
/**
 * 管理 Windows Raw Input 子进程与活动广播。
 * 监听只在已解析配置显式启用且存在桌面窗口时启动。
 * 关闭先截断活动转发，再结束子进程；旧进程退出前不启动第二个。
 * @module dsh-pet/runtime/electron-helper/main/typing-input
 */
const { spawn } = require('node:child_process');
const { readFileSync } = require('node:fs');
const path = require('node:path');

/** 通过标准输入传入包内源码，Electron 负责从 asar 读取，Windows PowerShell 不访问 asar 路径。 */
const COMPILE_COMMAND =
  "$ErrorActionPreference='Stop'; $reader=[IO.StreamReader]::new([Console]::OpenStandardInput(), [Text.Encoding]::UTF8); " +
  '$source=$reader.ReadToEnd(); ' +
  "Add-Type -TypeDefinition $source -ReferencedAssemblies 'System.dll','System.Windows.Forms.dll'; " +
  "[DshPetRawInput]::Run([int]$env:DSH_PET_RAW_INPUT_PARENT_PID, ($env:DSH_PET_RAW_INPUT_LETTERS -eq '1'))";

/** 创建可刷新的输入活动源；缺少 Windows PowerShell 或初始化失败时不影响宠物窗口。 */
function createTypingInput({ windows, readConfig }) {
  let generation = 0;
  let enabled = false;
  let showLetters = false;
  let child = null;
  let stopping = false;

  function broadcast(kind, letter) {
    let soundAssigned = false;
    for (const win of windows.values()) {
      if (win.isDestroyed() || win.webContents.isDestroyed()) continue;
      const playSound = !soundAssigned && win.isVisible() && !win.isMinimized();
      win.webContents.send('pet:typing-input', kind, playSound, letter);
      soundAssigned ||= playSound;
    }
  }

  function start() {
    if (!enabled || child || windows.size === 0) return;
    try {
      const source = readFileSync(path.join(__dirname, 'typing-input-win32.cs'), 'utf8');
      const systemRoot = process.env.SystemRoot;
      if (!systemRoot || !path.isAbsolute(systemRoot)) return;
      const exe = path.join(systemRoot, 'System32', 'WindowsPowerShell', 'v1.0', 'powershell.exe');
      const active = spawn(exe, ['-NoProfile', '-NonInteractive', '-Command', COMPILE_COMMAND], {
        env: {
          ...process.env,
          DSH_PET_RAW_INPUT_PARENT_PID: String(process.pid),
          DSH_PET_RAW_INPUT_LETTERS: showLetters ? '1' : '0',
        },
        stdio: ['pipe', 'pipe', 'ignore'],
        windowsHide: true,
      });
      child = active;
      active.once('error', () => {});
      active.stdin.on('error', () => {});
      active.stdout.on('error', () => {});
      active.stdout.on('data', (bytes) => {
        if (child !== active || stopping || !enabled) return;
        for (const byte of bytes) {
          if (byte === 75) broadcast('keyboard');
          else if (byte === 77) broadcast('mouse');
          else if (showLetters && byte >= 97 && byte <= 122) broadcast('keyboard', String.fromCharCode(byte - 32));
        }
      });
      active.once('close', () => {
        if (child !== active) return;
        child = null;
        const wasStopping = stopping;
        stopping = false;
        // 只有主动关闭期间重新启用才拉起新进程；初始化失败不循环重试。
        if (wasStopping) start();
      });
      active.stdin.end(source, 'utf8');
    } catch {
      // 可选效果无法初始化时保留普通动作。
    }
  }

  function stop() {
    generation += 1;
    enabled = false;
    showLetters = false;
    if (child && !stopping) {
      stopping = true;
      child.kill();
    }
  }

  async function refresh() {
    if (process.platform !== 'win32' || windows.size === 0) return;
    const own = ++generation;
    let shouldEnable = false;
    let shouldShowLetters = false;
    try {
      const main = (await readConfig())?.main;
      shouldEnable = main?.typingEffectsEnabled === true;
      shouldShowLetters = shouldEnable && main?.typingLettersGlobal === true;
    } catch {
      // 读不到有效配置时保持关闭。
    }
    if (own !== generation) return;
    if (!shouldEnable || windows.size === 0) {
      stop();
      return;
    }
    if (showLetters !== shouldShowLetters) stop();
    showLetters = shouldShowLetters;
    enabled = true;
    start();
  }

  return { refresh, stop };
}

module.exports = { createTypingInput };
