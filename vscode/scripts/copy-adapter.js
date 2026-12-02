// Copies the debug adapter build and the stub (DEBUG.PRG and friends) into the extension, for packaging.
const fs = require('fs');
const path = require('path');

const configuration = process.env.CONFIGURATION || 'Release';
const root = path.join(__dirname, '..', '..');

function copyFolder(from, to, filter = () => true) {
    if (!fs.existsSync(from)) {
        console.error(`Nothing at ${from}: build it first.`);
        process.exit(1);
    }
    fs.rmSync(to, { recursive: true, force: true });
    fs.mkdirSync(to, { recursive: true });
    for (const entry of fs.readdirSync(from, { withFileTypes: true })) {
        const source = path.join(from, entry.name);
        const target = path.join(to, entry.name);
        if (entry.isDirectory())
            copyFolder(source, target, filter);
        else if (filter(entry.name))
            fs.copyFileSync(source, target);
    }
}

copyFolder(path.join(root, 'src', 'BitMagic.X16Remote.Adapter', 'bin', configuration, 'net10.0'), path.join(__dirname, '..', 'adapter'), name => !name.endsWith('.pdb'));
copyFolder(path.join(root, 'x16', 'stub', 'app'), path.join(__dirname, '..', 'stub'));
console.log(`Copied the ${configuration} adapter and the stub.`);
