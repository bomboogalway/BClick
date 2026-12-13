import Foundation
import CryptoKit
import CommonCrypto

enum CryptoError: Error, LocalizedError {
    case emptyPairingCode
    case invalidHeader
    case unsupportedVersion(UInt8)
    case authenticationFailed(String)
    case packetTooShort
    case invalidNonceHeader
    case unexpectedEof

    var errorDescription: String? {
        switch self {
        case .emptyPairingCode: return "Pairing code cannot be empty."
        case .invalidHeader: return "Invalid BClick protocol header."
        case .unsupportedVersion(let v): return "Unsupported BClick protocol version \(v)."
        case .authenticationFailed(let m): return m
        case .packetTooShort: return "Encrypted packet too short."
        case .invalidNonceHeader: return "Unexpected nonce direction header."
        case .unexpectedEof: return "Connection closed during handshake."
        }
    }
}

/// 100% wire-compatible with BClick.Core.Security.CryptoSession (Windows .NET 8).
/// Uses CommonCrypto PBKDF2-SHA256 + RFC 5869 HKDF-SHA256 + CryptoKit AES-256-GCM (macOS 10.15 Catalina+).
final class CryptoSession {
    static let nonceSize = 12
    static let tagSize = 16
    private static let keySize = 32
    private static let handshakeNonceSize = 32
    private static let pbkdf2Iterations: UInt32 = 100_000

    private static let pskSalt = Data("BClick-LAN-PSK-v1".utf8)
    private static let clientProofLabel = Data("BClick-Client-Proof".utf8)
    private static let hostProofLabel = Data("BClick-Host-Proof".utf8)

    private let tcpTxKey: SymmetricKey
    private let tcpRxKey: SymmetricKey
    private let udpKey: SymmetricKey
    private let txDirectionByte: UInt8
    private let rxDirectionByte: UInt8

    private let txLock = NSLock()
    private let udpTxLock = NSLock()
    private var tcpTxCounter: Int64 = 0
    private var udpTxCounter: Int64 = 0

    private init(tcpTxKey: Data, tcpRxKey: Data, udpKey: Data, isHost: Bool) {
        self.tcpTxKey = SymmetricKey(data: tcpTxKey)
        self.tcpRxKey = SymmetricKey(data: tcpRxKey)
        self.udpKey = SymmetricKey(data: udpKey)
        self.txDirectionByte = isHost ? 0x01 : 0x02
        self.rxDirectionByte = isHost ? 0x02 : 0x01
    }

    static func deriveMasterKey(pairingCode: String) throws -> Data {
        let trimmed = pairingCode.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { throw CryptoError.emptyPairingCode }

        let passwordData = Data(trimmed.utf8)
        var derived = Data(count: keySize)
        let status = derived.withUnsafeMutableBytes { derivedBytes in
            pskSalt.withUnsafeBytes { saltBytes in
                passwordData.withUnsafeBytes { passBytes in
                    CCKeyDerivationPBKDF(
                        CCPBKDFAlgorithm(kCCPBKDF2),
                        passBytes.bindMemory(to: Int8.self).baseAddress,
                        passwordData.count,
                        saltBytes.bindMemory(to: UInt8.self).baseAddress,
                        pskSalt.count,
                        CCPseudoRandomAlgorithm(kCCPRFHmacAlgSHA256),
                        pbkdf2Iterations,
                        derivedBytes.bindMemory(to: UInt8.self).baseAddress,
                        keySize
                    )
                }
            }
        }
        guard status == kCCSuccess else {
            throw CryptoError.authenticationFailed("PBKDF2 derivation failed.")
        }
        return derived
    }

    /// RFC 5869 HKDF-SHA256 implemented via CryptoKit HMAC<SHA256> so it runs natively on macOS 10.15 Catalina.
    static func hkdfSha256(ikm: Data, salt: Data, info: Data, outputLength: Int) -> Data {
        let prkMac = HMAC<SHA256>.authenticationCode(for: ikm, using: SymmetricKey(data: salt))
        let prk = SymmetricKey(data: Data(prkMac))

        var okm = Data()
        var previous = Data()
        var counter: UInt8 = 1
        while okm.count < outputLength {
            var input = Data()
            input.append(previous)
            input.append(info)
            input.append(counter)
            let block = Data(HMAC<SHA256>.authenticationCode(for: input, using: prk))
            okm.append(block)
            previous = block
            counter &+= 1
        }
        return okm.prefix(outputLength)
    }

    private static func computeProof(masterKey: Data, label: Data, hostNonce: Data, clientNonce: Data) -> Data {
        var input = Data()
        input.append(label)
        input.append(hostNonce)
        input.append(clientNonce)
        return Data(HMAC<SHA256>.authenticationCode(for: input, using: SymmetricKey(data: masterKey)))
    }

    private static func randomBytes(_ count: Int) -> Data {
        var bytes = [UInt8](repeating: 0, count: count)
        _ = SecRandomCopyBytes(kSecRandomDefault, count, &bytes)
        return Data(bytes)
    }

    private static func constantTimeEqual(_ a: Data, _ b: Data) -> Bool {
        guard a.count == b.count else { return false }
        var diff: UInt8 = 0
        for i in 0..<a.count { diff |= a[i] ^ b[i] }
        return diff == 0
    }

    private static func createSession(masterKey: Data, hostNonce: Data, clientNonce: Data, isHost: Bool) -> CryptoSession {
        var salt = Data()
        salt.append(hostNonce)
        salt.append(clientNonce)

        let h2c = hkdfSha256(ikm: masterKey, salt: salt, info: Data("tcp-h2c".utf8), outputLength: keySize)
        let c2h = hkdfSha256(ikm: masterKey, salt: salt, info: Data("tcp-c2h".utf8), outputLength: keySize)
        let udp = hkdfSha256(ikm: masterKey, salt: salt, info: Data("udp-ptr".utf8), outputLength: keySize)

        return isHost
            ? CryptoSession(tcpTxKey: h2c, tcpRxKey: c2h, udpKey: udp, isHost: true)
            : CryptoSession(tcpTxKey: c2h, tcpRxKey: h2c, udpKey: udp, isHost: false)
    }

    static func performClientHandshake(
        readExact: (Int) throws -> Data,
        writeAll: (Data) throws -> Void,
        pairingCode: String
    ) throws -> CryptoSession {
        let masterKey = try deriveMasterKey(pairingCode: pairingCode)

        // 1. Read magic(4) + version(1) + hostNonce(32)
        let hello = try readExact(4 + 1 + handshakeNonceSize)
        guard String(data: hello.subdata(in: 0..<4), encoding: .ascii) == "BCLK" else {
            throw CryptoError.invalidHeader
        }
        guard hello[4] == 1 else {
            throw CryptoError.unsupportedVersion(hello[4])
        }

        let hostNonce = hello.subdata(in: 5..<(5 + handshakeNonceSize))
        let clientNonce = randomBytes(handshakeNonceSize)
        let clientProof = computeProof(masterKey: masterKey, label: clientProofLabel, hostNonce: hostNonce, clientNonce: clientNonce)

        // 2. Send clientNonce + clientProof
        var reply = Data()
        reply.append(clientNonce)
        reply.append(clientProof)
        try writeAll(reply)

        // 3. Read host acceptance byte
        let status = try readExact(1)
        guard status[0] == 0x01 else {
            throw CryptoError.authenticationFailed("Host rejected pairing code.")
        }

        // 4. Verify host mutual proof
        let hostProof = try readExact(32)
        let expected = computeProof(masterKey: masterKey, label: hostProofLabel, hostNonce: hostNonce, clientNonce: clientNonce)
        guard constantTimeEqual(hostProof, expected) else {
            throw CryptoError.authenticationFailed("Host failed mutual authentication.")
        }

        return createSession(masterKey: masterKey, hostNonce: hostNonce, clientNonce: clientNonce, isHost: false)
    }

    static func performHostHandshake(
        readExact: (Int) throws -> Data,
        writeAll: (Data) throws -> Void,
        pairingCode: String
    ) throws -> CryptoSession {
        let masterKey = try deriveMasterKey(pairingCode: pairingCode)
        let hostNonce = randomBytes(handshakeNonceSize)

        var hello = Data("BCLK".utf8)
        hello.append(1)
        hello.append(hostNonce)
        try writeAll(hello)

        let clientReply = try readExact(handshakeNonceSize + 32)
        let clientNonce = clientReply.subdata(in: 0..<handshakeNonceSize)
        let clientProof = clientReply.subdata(in: handshakeNonceSize..<(handshakeNonceSize + 32))
        let expected = computeProof(masterKey: masterKey, label: clientProofLabel, hostNonce: hostNonce, clientNonce: clientNonce)

        guard constantTimeEqual(clientProof, expected) else {
            try? writeAll(Data([0x00]))
            throw CryptoError.authenticationFailed("Client failed pairing code authentication.")
        }

        let hostProof = computeProof(masterKey: masterKey, label: hostProofLabel, hostNonce: hostNonce, clientNonce: clientNonce)
        var accept = Data([0x01])
        accept.append(hostProof)
        try writeAll(accept)

        return createSession(masterKey: masterKey, hostNonce: hostNonce, clientNonce: clientNonce, isHost: true)
    }

    func encryptTcp(_ plaintext: Data) throws -> Data {
        txLock.lock()
        tcpTxCounter += 1
        let counter = tcpTxCounter
        txLock.unlock()

        return try seal(plaintext: plaintext, key: tcpTxKey, kindByte: 0x54, counter: counter)
    }

    func decryptTcp(_ encrypted: Data) throws -> Data {
        return try open(encrypted: encrypted, key: tcpRxKey, kindByte: 0x54)
    }

    func encryptUdp(_ plaintext: Data) throws -> Data {
        udpTxLock.lock()
        udpTxCounter += 1
        let counter = udpTxCounter
        udpTxLock.unlock()

        return try seal(plaintext: plaintext, key: udpKey, kindByte: 0x55, counter: counter)
    }

    func decryptUdp(_ encrypted: Data) throws -> Data {
        return try open(encrypted: encrypted, key: udpKey, kindByte: 0x55)
    }

    private func seal(plaintext: Data, key: SymmetricKey, kindByte: UInt8, counter: Int64) throws -> Data {
        var nonceData = Data(count: CryptoSession.nonceSize)
        nonceData[0] = txDirectionByte
        nonceData[1] = kindByte
        nonceData[2] = 0
        nonceData[3] = 0
        var leCounter = counter.littleEndian
        withUnsafeBytes(of: &leCounter) { src in
            nonceData.replaceSubrange(4..<12, with: src)
        }

        let nonce = try AES.GCM.Nonce(data: nonceData)
        let sealed = try AES.GCM.seal(plaintext, using: key, nonce: nonce)

        var out = Data(capacity: CryptoSession.nonceSize + sealed.ciphertext.count + CryptoSession.tagSize)
        out.append(nonceData)
        out.append(sealed.ciphertext)
        out.append(sealed.tag)
        return out
    }

    private func open(encrypted: Data, key: SymmetricKey, kindByte: UInt8) throws -> Data {
        guard encrypted.count >= CryptoSession.nonceSize + CryptoSession.tagSize else {
            throw CryptoError.packetTooShort
        }
        guard encrypted[0] == rxDirectionByte, encrypted[1] == kindByte else {
            throw CryptoError.invalidNonceHeader
        }
        let nonceData = encrypted.subdata(in: 0..<CryptoSession.nonceSize)
        let cipherEnd = encrypted.count - CryptoSession.tagSize
        let ciphertext = encrypted.subdata(in: CryptoSession.nonceSize..<cipherEnd)
        let tag = encrypted.subdata(in: cipherEnd..<encrypted.count)

        let box = try AES.GCM.SealedBox(nonce: AES.GCM.Nonce(data: nonceData), ciphertext: ciphertext, tag: tag)
        return try AES.GCM.open(box, using: key)
    }
}
