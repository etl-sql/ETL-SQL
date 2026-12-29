import type { ChildProcess } from 'child_process';

const running = new Set<ChildProcess>();

/** Remembers a process that this window started, until it ends. */
export function trackProcess<T extends ChildProcess>(child: T): T {
    running.add(child);
    child.once('exit', () => running.delete(child));
    child.once('error', () => running.delete(child));
    return child;
}

/**
 * Stops the processes that this window started, and no others. Never stop processes by name: a job in a terminal,
 * an Orchestrator and the other VS Code windows run programs with the same names (#400).
 */
export function stopOwnProcesses(): void {
    for (const child of running) {
        child.kill('SIGKILL');
    }
    running.clear();
}
