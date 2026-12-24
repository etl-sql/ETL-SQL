import { afterEach, describe, expect, it } from 'vitest';
import * as cp from 'child_process';
import * as fs from 'fs';
import * as path from 'path';
import { stopOwnProcesses, trackProcess } from '../ownProcesses';

describe('stopOwnProcesses', () => {
    const started: cp.ChildProcess[] = [];
    const start = () => {
        const child = cp.spawn(process.execPath, ['-e', 'setInterval(() => {}, 1000)'], { stdio: 'ignore' });
        started.push(child);
        return child;
    };
    const ended = (child: cp.ChildProcess) => new Promise<void>(resolve => child.once('exit', () => resolve()));

    afterEach(() => started.splice(0).forEach(child => child.kill()));

    it('stops only the processes that this window started', async () => {
        const own = trackProcess(start());
        const other = start();
        const ownEnded = ended(own);
        stopOwnProcesses();
        await ownEnded;
        await new Promise(resolve => setTimeout(resolve, 200));
        expect(other.exitCode).toBeNull();
        expect(other.signalCode).toBeNull();
        expect(() => process.kill(other.pid!, 0)).not.toThrow();
    });

    it('forgets a process that ended', async () => {
        const child = trackProcess(start());
        const childEnded = ended(child);
        child.kill();
        await childEnded;
        expect(() => stopOwnProcesses()).not.toThrow();
    });

    it('never selects processes by name', () => {
        const folder = path.join(__dirname, '..');
        for (const file of fs.readdirSync(folder).filter(name => name.endsWith('.ts'))) {
            expect(fs.readFileSync(path.join(folder, file), 'utf8'), file).not.toMatch(/taskkill|pkill|killall/);
        }
    });
});
