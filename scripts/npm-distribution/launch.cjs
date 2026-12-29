'use strict';
const { spawn } = require('node:child_process');
const path = require('node:path');

module.exports = function launch(tool) {
    const { version, optionalDependencies } = require('./package.json');
    const target = process.platform === 'win32' ? 'win' : process.platform;
    const name = '@etl-sql/cli-' + target + '-' + process.arch;
    if (!Object.hasOwn(optionalDependencies, name)) {
        console.error('ETL-SQL does not support ' + process.platform + '/' + process.arch + '.');
        process.exitCode = 1;
        return;
    }
    let manifest;
    try {
        manifest = require.resolve(name + '/package.json');
        const installed = require(manifest);
        if (installed.name !== name || installed.version !== version) throw new Error('Platform package mismatch');
    } catch {
        console.error('ETL-SQL requires ' + name + '@' + version + '. Reinstall with npm install --global etl-sql@' + version + ' --include=optional.');
        process.exitCode = 1;
        return;
    }
    const executable = path.join(path.dirname(manifest), 'bin', tool + (process.platform === 'win32' ? '.exe' : ''));
    const child = spawn(executable, process.argv.slice(2), { stdio: 'inherit', shell: false });
    child.on('error', error => {
        console.error('Cannot launch ' + tool + ' (' + error.code + '). Check executable permissions and runtime dependencies.');
        process.exitCode = 1;
    });
    child.on('exit', (code, signal) => {
        if (signal) process.kill(process.pid, signal);
        else process.exitCode = code;
    });
};
