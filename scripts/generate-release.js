const fs = require('fs');
const path = require('path');
const { execFileSync } = require('child_process');

function git(args, allowFailure = false) {
    try {
        return execFileSync('git', args, { encoding: 'utf8', stdio: ['ignore', 'pipe', 'ignore'] });
    } catch (error) {
        if (allowFailure) return '';
        throw error;
    }
}

/**
 * @param {string} [projectDir] - Project directory relative to repo root, e.g. "v2" or "v3".
 *                                 If omitted, defaults to "v2".
 */
function getVersionInfo(projectDir) {
    try {
        projectDir = projectDir || 'v2';

        const infoPath = path.join(__dirname, '..', projectDir, 'Info.json');
        const infoContent = fs.readFileSync(infoPath, 'utf8');
        const info = JSON.parse(infoContent);

        const baseVersion = info.Version || '1.0.0';
        const displayName = info.DisplayName || 'Iridium';

        const vmPath = path.join(__dirname, '..', projectDir, 'VersionManager.cs');
        const vmContent = fs.readFileSync(vmPath, 'utf8');

        const typeMatch = vmContent.match(/public\s+static\s+VersionType\s+Type\s*=>\s*VersionType\.(\w+)\s*;/);
        const minorMatch = vmContent.match(/public\s+const\s+int\s+MinorVersion\s*=\s*(\d+)\s*;/);

        const vtype = typeMatch ? typeMatch[1].toLowerCase() : 'release';
        const minor = minorMatch ? minorMatch[1] : '0';

        let versionTag;
        let releaseName;
        let tagName;

        if (vtype === 'release') {
            versionTag = baseVersion;
            releaseName = `${displayName} ${baseVersion}`;
            tagName = `v${baseVersion}`;
        } else {
            versionTag = `${baseVersion}-${vtype}${minor}`;
            releaseName = `${displayName} ${baseVersion} ${vtype}${minor}`;
            tagName = `v${baseVersion}-${vtype}${minor}`;
        }

        return {
            VERSION_TAG: versionTag,
            RELEASE_NAME: releaseName,
            TAG_NAME: tagName
        };

    } catch (error) {
        console.error('Error reading version info:', error.message);
        return {
            VERSION_TAG: '1.0.0',
            RELEASE_NAME: 'Iridium 1.0.0',
            TAG_NAME: 'v1.0.0'
        };
    }
}

/**
 * 获取上一个 tag
 * @param {boolean} [excludePrerelease=false] - true 时跳过 beta/prerelease 等预发布 tag，只找正式版 tag
 */
function getLastReleaseTag(excludePrerelease = false) {
    try {
        if (excludePrerelease) {
            // 遍历所有可从 HEAD~1 到达的 tag，找到最近的一个正式版 tag（_final 后缀）
            const tags = git(['tag', '--merged', 'HEAD~1', '--sort=-version:refname'], true).trim().split('\n').filter(Boolean);
            for (const tag of tags) {
                if (tag.endsWith('_final')) {
                    return tag;
                }
            }
            // 没有正式版 tag 时降级到最近的一个 tag（任意类型）
            const tag = git(['describe', '--tags', '--abbrev=0', 'HEAD~1'], true).trim();
            return tag || null;
        } else {
            const tag = git(['describe', '--tags', '--abbrev=0', 'HEAD~1'], true).trim();
            return tag || null;
        }
    } catch (error) {
        return null;
    }
}

/**
 * 获取从上一个 release 到现在的所有 commit
 * @param {boolean} [excludePrerelease=false] - true 时只从上一个正式版 tag 开始算
 */
function getCommitLogSinceLastRelease(excludePrerelease = false) {
    try {
        const lastTag = getLastReleaseTag(excludePrerelease);
        // Resolve the selected tag as a commit before passing it to git log. Both calls
        // bypass the shell, and the second receives only a full object ID as a revision.
        const lastCommit = lastTag
            ? git(['rev-parse', '--verify', '--quiet', '--end-of-options', lastTag + '^{commit}'], true).trim()
            : '';
        const logArgs = ['log'];
        if (lastCommit) logArgs.push(lastCommit + '..HEAD');
        logArgs.push('--oneline');
        const log = git(logArgs).trim();
        if (!log) return [];
        
        const commits = log.split('\n').map(line => {
            const [hash, ...rest] = line.split(' ');
            return {
                hash: hash,
                message: rest.join(' ')
            };
        });
        return commits;
    } catch (error) {
        console.error('Error reading commit log:', error.message);
        return [];
    }
}

/**
 * 获取最近的 commit（fallback）
 */
function getCommitLog(limit = 20) {
    try {
        const parsedLimit = Number(limit);
        const safeLimit = Number.isFinite(parsedLimit) ? Math.max(0, Math.trunc(parsedLimit)) : 20;
        const log = git(['log', '--oneline', '-' + safeLimit]).trim();
        const commits = log.split('\n').map(line => {
            const [hash, ...rest] = line.split(' ');
            return {
                hash: hash,
                message: rest.join(' ')
            };
        });
        return commits;
    } catch (error) {
        console.error('Error reading commit log:', error.message);
        return [];
    }
}

/**
 * 读取 CHANGELOG.md 内容
 */
function getChangelog() {
    try {
        const changelogPath = path.join(__dirname, '..', '.github', 'workflows', 'CHANGELOG.md');
        if (!fs.existsSync(changelogPath)) {
            return null;
        }
        
        const content = fs.readFileSync(changelogPath, 'utf8');
        const lines = content.split('\n');
        const cleanedLines = lines.filter(line => !line.trim().startsWith('<!--') && !line.trim().startsWith('-->'));
        const cleanedContent = cleanedLines.join('\n').trim();
        
        return cleanedContent || null;
    } catch (error) {
        return null;
    }
}

/**
 * 读取 CHANGELOG.md.backup 内容
 */
function getChangelogBackup() {
    try {
        const backupPath = path.join(__dirname, '..', '.github', 'workflows', 'CHANGELOG.md.backup');
        if (!fs.existsSync(backupPath)) {
            return null;
        }
        
        const content = fs.readFileSync(backupPath, 'utf8');
        const lines = content.split('\n');
        const cleanedLines = lines.filter(line => !line.trim().startsWith('<!--') && !line.trim().startsWith('-->'));
        const cleanedContent = cleanedLines.join('\n').trim();
        
        return cleanedContent || null;
    } catch (error) {
        return null;
    }
}

/**
 * 检查 CHANGELOG 是否有变化
 */
function hasChangelogChanged() {
    const current = getChangelog();
    const backup = getChangelogBackup();
    
    if (!current) return false;
    if (!backup) return true;
    
    return current.trim() !== backup.trim();
}

/**
 * 生成 Release Body
 */
function generateReleaseBody(versionTag, commitSha, options = {}) {
    const buildDate = new Date().toISOString().split('T')[0];
    const { includeChangelog = true, includeCommits = true } = options;
    
    // 判断版本类型：预发布版还是正式版（snapshot/nightly/beta 均视为测试版）
    const isPrerelease = ['beta', 'prerelease', 'nightly', 'snapshot'].some(t => versionTag.includes(t));
    
    let changelogSection = '';
    let commitSection = '';
    
    if (includeChangelog && hasChangelogChanged()) {
        const changelog = getChangelog();
        if (changelog) {
            changelogSection = `#### 更新日志 / Changelog

${changelog}

---`;
        }
    }
    
    if (includeCommits) {
        const commits = getCommitLogSinceLastRelease(!isPrerelease);
        if (commits.length > 0) {
            commitSection = `#### 提交记录 / Commits

| Hash | Message |
|------|---------|
${commits.map(c => `| \`${c.hash}\` | ${c.message} |`).join('\n')}

---`;
        }
    }
    
    const body = `## ${versionTag}

${changelogSection}
${commitSection}
> Please Use the version that fits your ADOFAI version.
`.trim();
    
    return body;
}

module.exports = {
    getVersionInfo,
    getLastReleaseTag,
    getCommitLogSinceLastRelease,
    getCommitLog,
    getChangelog,
    getChangelogBackup,
    hasChangelogChanged,
    generateReleaseBody
};
